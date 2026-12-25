using System;
using System.Collections.Generic;
using System.Text;
using AuditFlow.Internal;

namespace AuditFlow
{
    /// <summary>
    /// Type of operation recorded by an <see cref="AuditEntry"/>.
    /// </summary>
    public enum AuditAction
    {
        /// <summary>A new record was inserted.</summary>
        Insert = 1,

        /// <summary>An existing record was updated.</summary>
        Update = 2,

        /// <summary>A record was deleted.</summary>
        Delete = 3
    }

    /// <summary>
    /// A single field-level change within an <see cref="AuditEntry"/>.
    /// </summary>
    public sealed class FieldChange
    {
        /// <summary>Creates an empty field change (for serializers and object initializers).</summary>
        public FieldChange()
        {
        }

        /// <summary>Creates a populated field change.</summary>
        public FieldChange(string fieldName, string? oldValue, string? newValue, bool isMasked = false)
        {
            FieldName = fieldName ?? throw new ArgumentNullException(nameof(fieldName));
            OldValue = oldValue;
            NewValue = newValue;
            IsMasked = isMasked;
        }

        /// <summary>Recorded field name (the <see cref="AuditColumnAttribute"/> name when present, otherwise the property name).</summary>
        public string FieldName { get; set; } = string.Empty;

        /// <summary>Formatted value before the change (<c>null</c> for inserts or null values).</summary>
        public string? OldValue { get; set; }

        /// <summary>Formatted value after the change (<c>null</c> for deletes or null values).</summary>
        public string? NewValue { get; set; }

        /// <summary><c>true</c> when the values were masked or redacted before being recorded.</summary>
        public bool IsMasked { get; set; }

        /// <inheritdoc />
        public override string ToString()
        {
            return FieldName + ": " + (OldValue ?? "null") + " -> " + (NewValue ?? "null");
        }
    }

    /// <summary>
    /// A single audit record describing a change to one entity instance.
    /// </summary>
    public sealed class AuditEntry
    {
        private string? _changesJson;
        private IList<FieldChange> _changes = new List<FieldChange>();

        /// <summary>Store-assigned identifier (0 until persisted).</summary>
        public long Id { get; set; }

        /// <summary>Logical table name of the affected entity.</summary>
        public string TableName { get; set; } = string.Empty;

        /// <summary>CLR type name of the affected entity, when known.</summary>
        public string? EntityType { get; set; }

        /// <summary>Primary key of the affected record. Composite keys are joined deterministically.</summary>
        public string PrimaryKey { get; set; } = string.Empty;

        /// <summary>Operation type.</summary>
        public AuditAction Action { get; set; }

        /// <summary>Identifier of the actor who performed the change.</summary>
        public string? ActorId { get; set; }

        /// <summary>Display name of the actor who performed the change.</summary>
        public string? ActorName { get; set; }

        /// <summary>Tenant identifier for multi-tenant deployments.</summary>
        public string? TenantId { get; set; }

        /// <summary>Correlation identifier linking several entries to one logical operation.</summary>
        public string? CorrelationId { get; set; }

        /// <summary>Optional business justification for the change.</summary>
        public string? AuditReason { get; set; }

        /// <summary>Optional free-form metadata serialized as JSON (for example client address or host name).</summary>
        public string? MetadataJson { get; set; }

        /// <summary>UTC timestamp of the change.</summary>
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Tamper-evidence: <see cref="EntryHash"/> of the previous entry in the same integrity chain, or <c>null</c>
        /// for the first entry of a chain and for entries that are not chained.
        /// </summary>
        public string? PrevHash { get; set; }

        /// <summary>
        /// Tamper-evidence: hash (or keyed signature) of this entry computed over its canonical form, which includes
        /// <see cref="PrevHash"/>. <c>null</c> for entries that are not chained.
        /// </summary>
        public string? EntryHash { get; set; }

        /// <summary>
        /// Tamper-evidence: identifier of the algorithm that produced <see cref="EntryHash"/>
        /// (for example <c>"SHA256"</c> or <c>"HMACSHA256"</c>). <c>null</c> for entries that are not chained.
        /// </summary>
        public string? HashAlgorithm { get; set; }

        /// <summary>Field-level changes. Never <c>null</c>.</summary>
        public IList<FieldChange> Changes
        {
            get => _changes;
            set
            {
                _changes = value ?? new List<FieldChange>();
                _changesJson = null;
            }
        }

        /// <summary>
        /// JSON representation of <see cref="Changes"/>. Computed from <see cref="Changes"/> unless explicitly assigned
        /// (for example when materialized from storage). Assigning <c>null</c> restores the computed behavior.
        /// </summary>
        public string ChangesJson
        {
            get => _changesJson ?? BuildChangesJson();
            set => _changesJson = value;
        }

        /// <summary>
        /// Serializes <see cref="Changes"/> to a compact JSON array:
        /// <c>[{"Field":"Name","Old":"a","New":"b"},{"Field":"Secret","Old":"***","New":"***","Masked":true}]</c>.
        /// </summary>
        public string BuildChangesJson()
        {
            return BuildChangesJson(_changes);
        }

        /// <summary>Serializes a list of field changes to the AuditFlow changes JSON format.</summary>
        public static string BuildChangesJson(IEnumerable<FieldChange>? changes)
        {
            if (changes == null) return "[]";

            var sb = new StringBuilder(128);
            sb.Append('[');
            bool first = true;
            foreach (var c in changes)
            {
                if (c == null) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"Field\":");
                AuditJson.WriteString(sb, c.FieldName);
                sb.Append(",\"Old\":");
                AuditJson.WriteString(sb, c.OldValue);
                sb.Append(",\"New\":");
                AuditJson.WriteString(sb, c.NewValue);
                if (c.IsMasked) sb.Append(",\"Masked\":true");
                sb.Append('}');
            }
            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>
        /// Parses the AuditFlow changes JSON format without external dependencies. Unknown properties are ignored;
        /// non-string scalar values are returned in their JSON textual form.
        /// </summary>
        /// <param name="json">JSON array produced by <see cref="BuildChangesJson()"/>.</param>
        /// <param name="changes">Parsed changes, or an empty list when parsing fails.</param>
        /// <returns><c>true</c> when the payload is a well-formed changes array.</returns>
        public static bool TryParseChangesJson(string? json, out IList<FieldChange> changes)
        {
            var result = new List<FieldChange>();
            changes = result;
            if (string.IsNullOrWhiteSpace(json)) return false;

            try
            {
                var reader = new AuditJsonReader(json!);
                reader.Expect('[');
                if (!reader.TryConsume(']'))
                {
                    do
                    {
                        result.Add(ReadChange(reader));
                    } while (reader.TryConsume(','));
                    reader.Expect(']');
                }

                if (!reader.AtEnd)
                {
                    result.Clear();
                    return false;
                }
                return true;
            }
            catch (FormatException)
            {
                result.Clear();
                return false;
            }
        }

        private static FieldChange ReadChange(AuditJsonReader reader)
        {
            var change = new FieldChange();
            reader.Expect('{');
            if (reader.TryConsume('}')) return change;
            do
            {
                var name = reader.ReadString();
                reader.Expect(':');
                switch (name)
                {
                    case "Field":
                        change.FieldName = reader.ReadScalarAsString() ?? string.Empty;
                        break;
                    case "Old":
                        change.OldValue = reader.ReadScalarAsString();
                        break;
                    case "New":
                        change.NewValue = reader.ReadScalarAsString();
                        break;
                    case "Masked":
                        change.IsMasked = reader.ReadBoolean();
                        break;
                    default:
                        reader.SkipValue();
                        break;
                }
            } while (reader.TryConsume(','));
            reader.Expect('}');
            return change;
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return Action + " " + TableName + "[" + PrimaryKey + "] (" + _changes.Count + " changes)";
        }
    }
}
