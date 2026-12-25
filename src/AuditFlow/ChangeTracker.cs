using System;
using System.Collections.Generic;

namespace AuditFlow
{
    /// <summary>
    /// Point-in-time copy of an entity's auditable property values, used to detect changes later.
    /// </summary>
    public sealed class AuditSnapshot
    {
        internal AuditSnapshot(AuditTypeMetadata metadata, object?[] values)
        {
            Metadata = metadata;
            Values = values;
        }

        /// <summary>Metadata of the snapshotted entity type.</summary>
        public AuditTypeMetadata Metadata { get; }

        internal object?[] Values { get; }

        /// <summary>Returns the captured value of a property, or <c>null</c> when the property is unknown.</summary>
        public object? GetValue(string propertyName)
        {
            var props = Metadata.Properties;
            for (int i = 0; i < props.Count; i++)
            {
                if (string.Equals(props[i].Name, propertyName, StringComparison.OrdinalIgnoreCase))
                    return Values[i];
            }
            return null;
        }
    }

    /// <summary>
    /// Stateless change detection engine. Uses compiled accessors and typed equality; honors
    /// <see cref="AuditIgnoreAttribute"/>, <see cref="AuditMaskAttribute"/>, <see cref="AuditTableAttribute"/>,
    /// <see cref="AuditColumnAttribute"/> and <see cref="AuditKeyAttribute"/>.
    /// </summary>
    public static class ChangeTracker
    {
        /// <summary>
        /// Compares two instances. A <c>null</c> original produces an insert entry, a <c>null</c> modified instance
        /// produces a delete entry, otherwise an update entry is produced when at least one field changed.
        /// </summary>
        /// <returns>The entry, or <c>null</c> when nothing changed, both inputs are <c>null</c>, or the table is excluded.</returns>
        public static AuditEntry? DetectChanges<T>(T? original, T? modified, AuditOptions? options = null) where T : class
        {
            return DetectChanges(original, modified, null, null, options);
        }

        /// <summary>
        /// Compares two instances with explicit table name and primary key overrides (<c>null</c> means auto-resolve).
        /// </summary>
        public static AuditEntry? DetectChanges<T>(
            T? original,
            T? modified,
            string? tableName,
            string? primaryKey,
            AuditOptions? options = null) where T : class
        {
            if (original == null && modified == null) return null;
            if (original == null) return CreateInsert(modified!, tableName, primaryKey, options);
            if (modified == null) return CreateDelete(original, tableName, primaryKey, options);

            options ??= new AuditOptions();
            var meta = ResolveMetadata(original, modified);
            var table = tableName ?? meta.TableName;
            if (!options.ShouldAuditTable(table)) return null;

            List<FieldChange>? changes = null;
            var props = meta.Properties;
            for (int i = 0; i < props.Count; i++)
            {
                var prop = props[i];
                if (!IsAudited(prop, table, options)) continue;
                if (prop.ValuesEqual(original, modified)) continue;
                AddChange(ref changes, prop, prop.Getter(original), prop.Getter(modified), options, compareRendered: true);
            }

            if (changes == null) return null;
            return CreateEntry(meta, table, primaryKey ?? meta.ResolvePrimaryKey(modified), AuditAction.Update, changes);
        }

        /// <summary>Creates an insert entry recording the initial values of the entity.</summary>
        public static AuditEntry? CreateInsert<T>(T entity, AuditOptions? options = null) where T : class
        {
            return CreateInsert(entity, null, null, options);
        }

        /// <summary>Creates an insert entry with explicit table name and primary key overrides.</summary>
        public static AuditEntry? CreateInsert<T>(T entity, string? tableName, string? primaryKey, AuditOptions? options = null) where T : class
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            options ??= new AuditOptions();
            var meta = ResolveMetadata<T>(entity, null);
            var table = tableName ?? meta.TableName;
            if (!options.ShouldAuditTable(table)) return null;

            List<FieldChange>? changes = null;
            if (options.TrackInsertedValues)
            {
                foreach (var prop in meta.Properties)
                {
                    if (!IsAudited(prop, table, options)) continue;
                    var value = prop.Getter(entity);
                    if (value == null && !options.IncludeUnchangedOnInsert) continue;
                    AddChange(ref changes, prop, null, value, options, compareRendered: false);
                }
            }

            return CreateEntry(meta, table, primaryKey ?? meta.ResolvePrimaryKey(entity), AuditAction.Insert, changes);
        }

        /// <summary>Creates a delete entry recording the final values of the entity.</summary>
        public static AuditEntry? CreateDelete<T>(T entity, AuditOptions? options = null) where T : class
        {
            return CreateDelete(entity, null, null, options);
        }

        /// <summary>Creates a delete entry with explicit table name and primary key overrides.</summary>
        public static AuditEntry? CreateDelete<T>(T entity, string? tableName, string? primaryKey, AuditOptions? options = null) where T : class
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            options ??= new AuditOptions();
            var meta = ResolveMetadata<T>(entity, null);
            var table = tableName ?? meta.TableName;
            if (!options.ShouldAuditTable(table)) return null;

            List<FieldChange>? changes = null;
            if (options.TrackDeletedValues)
            {
                foreach (var prop in meta.Properties)
                {
                    if (!IsAudited(prop, table, options)) continue;
                    var value = prop.Getter(entity);
                    if (value == null && !options.IncludeUnchangedOnInsert) continue;
                    AddChange(ref changes, prop, value, null, options, compareRendered: false);
                }
            }

            return CreateEntry(meta, table, primaryKey ?? meta.ResolvePrimaryKey(entity), AuditAction.Delete, changes);
        }

        /// <summary>Captures the current auditable property values of an entity.</summary>
        public static AuditSnapshot Snapshot<T>(T entity) where T : class
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            var meta = ResolveMetadata<T>(entity, null);
            return Snapshot(meta, entity);
        }

        internal static AuditSnapshot Snapshot(AuditTypeMetadata meta, object entity)
        {
            var props = meta.Properties;
            var values = new object?[props.Count];
            for (int i = 0; i < props.Count; i++)
            {
                values[i] = props[i].Getter(entity);
            }
            return new AuditSnapshot(meta, values);
        }

        /// <summary>Compares a snapshot with the current state of the same entity.</summary>
        /// <returns>An update entry, or <c>null</c> when nothing changed.</returns>
        public static AuditEntry? DetectChangesFromSnapshot<T>(AuditSnapshot snapshot, T current, AuditOptions? options = null) where T : class
        {
            return DetectChangesFromSnapshot(snapshot, current, null, null, options);
        }

        /// <summary>Compares a snapshot with the current state using explicit table name and primary key overrides.</summary>
        public static AuditEntry? DetectChangesFromSnapshot<T>(
            AuditSnapshot snapshot,
            T current,
            string? tableName,
            string? primaryKey,
            AuditOptions? options = null) where T : class
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            if (current == null) throw new ArgumentNullException(nameof(current));
            return DetectChangesFromSnapshot(snapshot, (object)current, tableName, primaryKey, options ?? new AuditOptions());
        }

        internal static AuditEntry? DetectChangesFromSnapshot(
            AuditSnapshot snapshot,
            object current,
            string? tableName,
            string? primaryKey,
            AuditOptions options)
        {
            var meta = snapshot.Metadata;
            if (!meta.EntityType.IsInstanceOfType(current))
                throw new ArgumentException("The entity type does not match the snapshot type '" + meta.EntityTypeName + "'.", nameof(current));

            var table = tableName ?? meta.TableName;
            if (!options.ShouldAuditTable(table)) return null;

            List<FieldChange>? changes = null;
            var props = meta.Properties;
            for (int i = 0; i < props.Count; i++)
            {
                var prop = props[i];
                if (!IsAudited(prop, table, options)) continue;
                var oldValue = snapshot.Values[i];
                var newValue = prop.Getter(current);
                if (AuditValueComparer.BoxedEquals(oldValue, newValue)) continue;
                AddChange(ref changes, prop, oldValue, newValue, options, compareRendered: true);
            }

            if (changes == null) return null;
            return CreateEntry(meta, table, primaryKey ?? meta.ResolvePrimaryKey(current), AuditAction.Update, changes);
        }

        /// <summary>
        /// Renders a raw property value as recorded text, applying the configured redactor, masking and truncation.
        /// </summary>
        public static string? RenderValue(AuditPropertyAccessor property, object? rawValue, AuditOptions options)
        {
            if (property == null) throw new ArgumentNullException(nameof(property));
            if (options == null) throw new ArgumentNullException(nameof(options));

            string? text;
            if (options.FieldRedactor != null)
                text = options.FieldRedactor.Redact(property.Name, rawValue, property.IsMasked);
            else if (property.IsMasked)
                text = rawValue == null ? null : (property.MaskValue ?? options.DefaultMaskValue);
            else
                text = AuditValueFormatter.Format(rawValue);

            return AuditValueFormatter.Truncate(text, options.MaxValueLength);
        }

        // ─── Helpers ──────────────────────────────────────────────

        private static bool IsAudited(AuditPropertyAccessor prop, string table, AuditOptions options)
        {
            if (prop.IsMasked && options.MaskBehavior == AuditMaskBehavior.Omit) return false;
            if (!options.ShouldAuditField(table, prop.FieldName)) return false;
            return string.Equals(prop.FieldName, prop.Name, StringComparison.Ordinal)
                || options.ShouldAuditField(table, prop.Name);
        }

        private static void AddChange(
            ref List<FieldChange>? changes,
            AuditPropertyAccessor prop,
            object? oldValue,
            object? newValue,
            AuditOptions options,
            bool compareRendered)
        {
            var oldText = RenderValue(prop, oldValue, options);
            var newText = RenderValue(prop, newValue, options);

            // Unmasked values that render identically (for example after truncation) are not a visible change.
            // Masked values always render identically, so the raw comparison performed by the caller is authoritative.
            bool masked = prop.IsMasked;
            if (compareRendered && !masked && string.Equals(oldText, newText, StringComparison.Ordinal))
                return;

            changes ??= new List<FieldChange>();
            changes.Add(new FieldChange(prop.FieldName, oldText, newText, masked));
        }

        private static AuditEntry CreateEntry(
            AuditTypeMetadata meta,
            string table,
            string? primaryKey,
            AuditAction action,
            List<FieldChange>? changes)
        {
            return new AuditEntry
            {
                TableName = table,
                EntityType = meta.EntityTypeName,
                PrimaryKey = primaryKey ?? string.Empty,
                Action = action,
                TimestampUtc = DateTime.UtcNow,
                Changes = (IList<FieldChange>?)changes ?? new List<FieldChange>()
            };
        }

        private static AuditTypeMetadata ResolveMetadata<T>(T? first, T? second) where T : class
        {
            var declared = typeof(T);
            if (!declared.IsInterface && !declared.IsAbstract && declared != typeof(object))
                return AuditTypeMetadata.Get(declared);

            // Declared type cannot be inspected meaningfully; use the runtime type, which must agree for both instances.
            var runtime = (first ?? second)!.GetType();
            if (first != null && second != null && first.GetType() != second.GetType())
                throw new ArgumentException("Both instances must have the same runtime type when compared through '" + declared.Name + "'.");
            return AuditTypeMetadata.Get(runtime);
        }
    }
}
