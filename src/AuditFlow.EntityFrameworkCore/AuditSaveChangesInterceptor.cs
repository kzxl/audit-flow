using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace AuditFlow.EntityFrameworkCore
{
    /// <summary>
    /// Entity Framework Core <see cref="SaveChangesInterceptor"/> that records an <see cref="AuditEntry"/> for every
    /// added, modified and deleted entity using two-phase capture:
    /// <list type="number">
    /// <item><b>Before save</b> (<c>SavingChanges</c>): original and current property values of modified and
    /// deleted entities, and the property values of added entities, are captured while they are still available.</item>
    /// <item><b>After save</b> (<c>SavedChanges</c>): database-generated values (identity keys, defaults) of added
    /// entities are resolved, the actor/enricher pipeline runs, and the entries are written.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// <para>
    /// When the store implements <see cref="ITransactionalAuditStore"/> and the provider is relational, entries are
    /// written on the context's connection and current transaction (<c>Database.CurrentTransaction</c>), which the
    /// interceptor never commits, rolls back or disposes. Begin an explicit transaction around
    /// <c>SaveChanges</c> to make the business change and its audit rows atomic; without one, entries are written
    /// right after EF Core's own transaction has committed. Otherwise <see cref="IAuditStore.SaveBatch"/> is used.
    /// </para>
    /// <para>
    /// Owned entities are recorded as their own entries (with the owner's table name and key when they share the
    /// owner's table). Shadow properties are recorded by name; they carry no CLR attributes, so masking and ignore
    /// rules for them must be expressed through <see cref="AuditOptions.ExcludeFields"/> or
    /// <see cref="AuditOptions.FieldRedactor"/>. A failure to write the audit entries is rethrown to the caller.
    /// </para>
    /// <para>The interceptor is thread-safe and can be registered as a singleton shared by many contexts.</para>
    /// </remarks>
    public sealed class AuditSaveChangesInterceptor : SaveChangesInterceptor
    {
        private readonly IAuditStore _store;
        private readonly AuditOptions _options;
        private readonly ConditionalWeakTable<DbContext, List<CapturedEntry>> _pending = new ConditionalWeakTable<DbContext, List<CapturedEntry>>();

        /// <summary>Creates the interceptor.</summary>
        /// <param name="store">Destination store.</param>
        /// <param name="options">Detection and pipeline options; a default instance is used when <c>null</c>.</param>
        public AuditSaveChangesInterceptor(IAuditStore store, AuditOptions? options = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _options = options ?? new AuditOptions();
        }

        /// <summary>Destination store.</summary>
        public IAuditStore Store => _store;

        /// <summary>Options used for detection and the save pipeline.</summary>
        public AuditOptions Options => _options;

        /// <summary>Optional predicate; entities for which it returns <c>false</c> are not audited.</summary>
        public Func<EntityEntry, bool>? EntityFilter { get; set; }

        // ─── Phase 1: capture ─────────────────────────────────────

        /// <inheritdoc />
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Capture(eventData.Context);
            return result;
        }

        /// <inheritdoc />
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Capture(eventData.Context);
            return new ValueTask<InterceptionResult<int>>(result);
        }

        // ─── Phase 2: resolve and write ───────────────────────────

        /// <inheritdoc />
        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            var context = eventData.Context;
            var entries = Complete(context);
            if (context != null && entries != null && entries.Count > 0)
            {
                var tx = CurrentTransaction(context);
                if (tx != null && _store is ITransactionalAuditStore transactional && context.Database.IsRelational())
                {
                    transactional.SaveBatch(context.Database.GetDbConnection(), tx, entries);
                }
                else
                {
                    _store.SaveBatch(entries);
                }
            }
            return result;
        }

        /// <inheritdoc />
        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            var context = eventData.Context;
            var entries = Complete(context);
            if (context != null && entries != null && entries.Count > 0)
            {
                var tx = CurrentTransaction(context);
                if (tx != null && _store is ITransactionalAuditStore transactional && context.Database.IsRelational())
                {
                    await transactional.SaveBatchAsync(context.Database.GetDbConnection(), tx, entries, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await _store.SaveBatchAsync(entries, cancellationToken).ConfigureAwait(false);
                }
            }
            return result;
        }

        /// <inheritdoc />
        public override void SaveChangesFailed(DbContextErrorEventData eventData)
        {
            Discard(eventData.Context);
        }

        /// <inheritdoc />
        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            Discard(eventData.Context);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public override void SaveChangesCanceled(DbContextEventData eventData)
        {
            Discard(eventData.Context);
        }

        /// <inheritdoc />
        public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
        {
            Discard(eventData.Context);
            return Task.CompletedTask;
        }

        // ─── Internals ────────────────────────────────────────────

        private static DbTransaction? CurrentTransaction(DbContext context)
        {
            return context.Database.CurrentTransaction?.GetDbTransaction();
        }

        private void Discard(DbContext? context)
        {
            if (context != null) _pending.Remove(context);
        }

        internal void Capture(DbContext? context)
        {
            if (context == null) return;

            var captured = new List<CapturedEntry>();
            var timestamp = DateTime.UtcNow;
            foreach (var entry in context.ChangeTracker.Entries())
            {
                AuditAction action;
                switch (entry.State)
                {
                    case EntityState.Added: action = AuditAction.Insert; break;
                    case EntityState.Modified: action = AuditAction.Update; break;
                    case EntityState.Deleted: action = AuditAction.Delete; break;
                    default: continue;
                }

                if (entry.Entity is AuditEntry || entry.Entity is FieldChange) continue;
                var table = ResolveTableName(entry);
                if (!_options.ShouldAuditTable(table)) continue;
                if (EntityFilter != null && !EntityFilter(entry)) continue;

                var item = new CapturedEntry(entry, table, action, timestamp);
                foreach (var property in entry.Properties)
                {
                    CaptureProperty(item, property);
                }

                if (action == AuditAction.Update && item.Changes.Count == 0) continue;
                if (action != AuditAction.Insert) item.PrimaryKey = ResolveKey(entry, useOriginal: action == AuditAction.Delete);
                captured.Add(item);
            }

            if (captured.Count == 0)
                _pending.Remove(context);
            else
                _pending.AddOrUpdate(context, captured);
        }

        private void CaptureProperty(CapturedEntry item, PropertyEntry property)
        {
            if (!TryResolveField(item, property.Metadata, out var fieldName, out var accessor)) return;
            bool masked = accessor != null
                ? accessor.IsMasked
                : property.Metadata.PropertyInfo?.GetCustomAttribute<AuditMaskAttribute>(true) != null;

            switch (item.Action)
            {
                case AuditAction.Insert:
                    if (!_options.TrackInsertedValues) return;
                    if (property.IsTemporary)
                    {
                        // Store-generated value: resolved after the save.
                        var placeholder = new FieldChange(fieldName, null, null, masked);
                        item.Changes.Add(placeholder);
                        item.Deferred.Add(new DeferredValue(placeholder, property.Metadata, accessor));
                        return;
                    }
                    var inserted = Render(accessor, property.Metadata, property.CurrentValue);
                    if (inserted != null || _options.IncludeUnchangedOnInsert)
                        item.Changes.Add(new FieldChange(fieldName, null, inserted, masked));
                    return;

                case AuditAction.Update:
                    if (!property.IsModified) return;
                    var originalRaw = property.OriginalValue;
                    var currentRaw = property.CurrentValue;
                    if (AuditValueComparer.BoxedEquals(originalRaw, currentRaw)) return;
                    var oldText = Render(accessor, property.Metadata, originalRaw);
                    var newText = Render(accessor, property.Metadata, currentRaw);
                    if (!masked && string.Equals(oldText, newText, StringComparison.Ordinal)) return;
                    item.Changes.Add(new FieldChange(fieldName, oldText, newText, masked));
                    return;

                case AuditAction.Delete:
                    if (!_options.TrackDeletedValues) return;
                    var deleted = Render(accessor, property.Metadata, property.OriginalValue);
                    if (deleted != null || _options.IncludeUnchangedOnInsert)
                        item.Changes.Add(new FieldChange(fieldName, deleted, null, masked));
                    return;
            }
        }

        internal List<AuditEntry>? Complete(DbContext? context)
        {
            if (context == null || !_pending.TryGetValue(context, out var captured)) return null;
            _pending.Remove(context);

            var provider = _options.ActorProvider;
            var result = new List<AuditEntry>(captured.Count);
            foreach (var item in captured)
            {
                if (item.Action == AuditAction.Insert)
                {
                    foreach (var deferred in item.Deferred)
                    {
                        var raw = item.Entry.Property(deferred.Property.Name).CurrentValue;
                        deferred.Change.NewValue = Render(deferred.Accessor, deferred.Property, raw);
                        if (deferred.Change.NewValue == null && !_options.IncludeUnchangedOnInsert)
                            item.Changes.Remove(deferred.Change);
                    }
                    item.PrimaryKey = ResolveKey(item.Entry, useOriginal: false);
                }

                var entry = new AuditEntry
                {
                    TableName = item.TableName,
                    EntityType = item.Entry.Metadata.ClrType.FullName ?? item.Entry.Metadata.ClrType.Name,
                    PrimaryKey = item.PrimaryKey ?? string.Empty,
                    Action = item.Action,
                    TimestampUtc = item.TimestampUtc,
                    Changes = item.Changes
                };

                entry.ActorId ??= provider?.ActorId;
                entry.ActorName ??= provider?.ActorName;
                entry.TenantId ??= provider?.TenantId;
                entry.CorrelationId ??= provider?.CorrelationId;
                foreach (var enricher in _options.Enrichers)
                {
                    enricher?.Enrich(entry);
                }
                result.Add(entry);
            }
            return result;
        }

        private bool TryResolveField(CapturedEntry item, IProperty property, out string fieldName, out AuditPropertyAccessor? accessor)
        {
            accessor = null;
            fieldName = property.Name;
            AuditMaskAttribute? fallbackMask = null;

            var info = property.PropertyInfo;
            if (info != null)
            {
                if (info.GetCustomAttribute<AuditIgnoreAttribute>(true) != null) return false;
                var clrType = item.Entry.Metadata.ClrType;
                if (info.DeclaringType != null && info.DeclaringType.IsAssignableFrom(clrType))
                    accessor = AuditTypeMetadata.Get(clrType).GetProperty(property.Name);
                if (accessor != null)
                {
                    fieldName = accessor.FieldName;
                }
                else
                {
                    var column = info.GetCustomAttribute<AuditColumnAttribute>(true);
                    if (column != null) fieldName = column.Name;
                    fallbackMask = info.GetCustomAttribute<AuditMaskAttribute>(true);
                }
            }

            if ((accessor != null && accessor.IsMasked || fallbackMask != null) && _options.MaskBehavior == AuditMaskBehavior.Omit) return false;
            if (!_options.ShouldAuditField(item.TableName, fieldName)) return false;
            return string.Equals(fieldName, property.Name, StringComparison.Ordinal)
                || _options.ShouldAuditField(item.TableName, property.Name);
        }

        private string? Render(AuditPropertyAccessor? accessor, IProperty property, object? raw)
        {
            if (accessor != null) return global::AuditFlow.ChangeTracker.RenderValue(accessor, raw, _options);

            var mask = property.PropertyInfo?.GetCustomAttribute<AuditMaskAttribute>(true);
            bool isMasked = mask != null;
            string? text;
            if (_options.FieldRedactor != null)
            {
                text = _options.FieldRedactor.Redact(property.Name, raw, isMasked);
            }
            else if (isMasked)
            {
                text = raw == null ? null : (mask!.MaskValue ?? _options.DefaultMaskValue);
            }
            else
            {
                text = AuditValueFormatter.Format(raw);
            }
            return AuditValueFormatter.Truncate(text, _options.MaxValueLength);
        }

        internal static string ResolveTableName(EntityEntry entry)
        {
            var clrType = entry.Metadata.ClrType;
            if (clrType.GetCustomAttribute<AuditTableAttribute>(true) != null)
                return AuditTypeMetadata.Get(clrType).TableName;
            return entry.Metadata.GetTableName() ?? clrType.Name;
        }

        internal static string ResolveKey(EntityEntry entry, bool useOriginal)
        {
            var key = entry.Metadata.FindPrimaryKey();
            if (key == null || key.Properties.Count == 0) return string.Empty;

            if (key.Properties.Count == 1)
                return KeyPart(entry, key.Properties[0], useOriginal) ?? string.Empty;

            // Same composite format as AuditTypeMetadata.ResolvePrimaryKey: separator and backslash are escaped.
            var separator = AuditTypeMetadata.CompositeKeySeparator;
            var sb = new StringBuilder();
            for (int i = 0; i < key.Properties.Count; i++)
            {
                if (i > 0) sb.Append(separator);
                var part = KeyPart(entry, key.Properties[i], useOriginal) ?? string.Empty;
                sb.Append(part.Replace("\\", "\\\\").Replace(separator, "\\" + separator));
            }
            return sb.ToString();
        }

        private static string? KeyPart(EntityEntry entry, IProperty property, bool useOriginal)
        {
            var value = entry.Property(property.Name);
            return AuditValueFormatter.FormatKey(useOriginal ? value.OriginalValue : value.CurrentValue);
        }

        private sealed class CapturedEntry
        {
            public CapturedEntry(EntityEntry entry, string tableName, AuditAction action, DateTime timestampUtc)
            {
                Entry = entry;
                TableName = tableName;
                Action = action;
                TimestampUtc = timestampUtc;
            }

            public EntityEntry Entry { get; }
            public string TableName { get; }
            public AuditAction Action { get; }
            public DateTime TimestampUtc { get; }
            public string? PrimaryKey { get; set; }
            public List<FieldChange> Changes { get; } = new List<FieldChange>();
            public List<DeferredValue> Deferred { get; } = new List<DeferredValue>();
        }

        private sealed class DeferredValue
        {
            public DeferredValue(FieldChange change, IProperty property, AuditPropertyAccessor? accessor)
            {
                Change = change;
                Property = property;
                Accessor = accessor;
            }

            public FieldChange Change { get; }
            public IProperty Property { get; }
            public AuditPropertyAccessor? Accessor { get; }
        }
    }
}
