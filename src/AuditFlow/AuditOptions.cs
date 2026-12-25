using System;
using System.Collections.Generic;

namespace AuditFlow
{
    /// <summary>
    /// Storage layout used by persistent stores.
    /// </summary>
    public enum AuditStorageMode
    {
        /// <summary>Header rows plus one detail row per field change.</summary>
        NormalizedTables = 1,

        /// <summary>Header rows only, with field changes stored in a JSON column.</summary>
        SingleTableJson = 2,

        /// <summary>Both detail rows and the JSON column are written.</summary>
        Both = 3
    }

    /// <summary>
    /// Behavior applied when a property marked with <see cref="AuditMaskAttribute"/> changes.
    /// </summary>
    public enum AuditMaskBehavior
    {
        /// <summary>Record the change with both the before and after values masked (default).</summary>
        RecordMasked = 0,

        /// <summary>Do not record changes to masked properties at all.</summary>
        Omit = 1
    }

    /// <summary>
    /// Configuration for change detection and persistence.
    /// </summary>
    public sealed class AuditOptions
    {
        private string _defaultMaskValue = "***";
        private int _maxValueLength = 4000;

        /// <summary>Tables to audit. When empty, every table not listed in <see cref="ExcludeTables"/> is audited.</summary>
        public ISet<string> IncludeTables { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Tables never audited.</summary>
        public ISet<string> ExcludeTables { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Fields never audited, as <c>"FieldName"</c> (all tables) or <c>"TableName.FieldName"</c>.</summary>
        public ISet<string> ExcludeFields { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Whether inserts record the initial field values. Default: <c>true</c>.</summary>
        public bool TrackInsertedValues { get; set; } = true;

        /// <summary>Whether deletes record the final field values. Default: <c>true</c>.</summary>
        public bool TrackDeletedValues { get; set; } = true;

        /// <summary>
        /// Whether inserts (and deletes) also record fields whose value is <c>null</c>. Default: <c>false</c>.
        /// </summary>
        public bool IncludeUnchangedOnInsert { get; set; }

        /// <summary>Maximum recorded value length; longer values are truncated. Default: 4000. Minimum: 1.</summary>
        public int MaxValueLength
        {
            get => _maxValueLength;
            set => _maxValueLength = value < 1 ? 1 : value;
        }

        /// <summary>Storage layout used by persistent stores. Default: <see cref="AuditStorageMode.NormalizedTables"/>.</summary>
        public AuditStorageMode StorageMode { get; set; } = AuditStorageMode.NormalizedTables;

        /// <summary>Database schema for audit tables. Default: <c>"dbo"</c>.</summary>
        public string SchemaName { get; set; } = "dbo";

        /// <summary>Prefix prepended to audit table names. Default: empty.</summary>
        public string TablePrefix { get; set; } = string.Empty;

        /// <summary>Base name of the audit header table. Default: <c>"AuditLog"</c>.</summary>
        public string AuditTableName { get; set; } = "AuditLog";

        /// <summary>Base name of the audit detail table. Default: <c>"AuditLogDetail"</c>.</summary>
        public string AuditDetailTableName { get; set; } = "AuditLogDetail";

        /// <summary>
        /// Whether persistent stores read and write the tamper-evidence columns (<see cref="AuditEntry.PrevHash"/>,
        /// <see cref="AuditEntry.EntryHash"/>, <see cref="AuditEntry.HashAlgorithm"/>). The columns are added
        /// idempotently by <see cref="IAuditStore.EnsureCreated"/> when enabled. Default: <c>false</c>, so existing
        /// schemas keep working unchanged.
        /// </summary>
        public bool EnableIntegrityColumns { get; set; }

        /// <summary>Mask recorded for <see cref="AuditMaskAttribute"/> properties without an explicit mask. Default: <c>"***"</c>.</summary>
        public string DefaultMaskValue
        {
            get => _defaultMaskValue;
            set => _defaultMaskValue = value ?? "***";
        }

        /// <summary>Behavior for changes to masked properties. Default: <see cref="AuditMaskBehavior.RecordMasked"/>.</summary>
        public AuditMaskBehavior MaskBehavior { get; set; } = AuditMaskBehavior.RecordMasked;

        /// <summary>Enrichers applied to every entry before it is saved through an <see cref="AuditContext"/>.</summary>
        public IList<IAuditEnricher> Enrichers { get; } = new List<IAuditEnricher>();

        /// <summary>Ambient actor information applied to entries before they are saved.</summary>
        public IAuditActorProvider? ActorProvider { get; set; }

        /// <summary>Optional custom value renderer invoked for every recorded value.</summary>
        public IAuditFieldRedactor? FieldRedactor { get; set; }

        /// <summary>Effective header table name (<see cref="TablePrefix"/> + <see cref="AuditTableName"/>).</summary>
        public string ResolvedAuditTableName => (TablePrefix ?? string.Empty) + AuditTableName;

        /// <summary>Effective detail table name (<see cref="TablePrefix"/> + <see cref="AuditDetailTableName"/>).</summary>
        public string ResolvedAuditDetailTableName => (TablePrefix ?? string.Empty) + AuditDetailTableName;

        /// <summary>Returns <c>true</c> when the table should be audited.</summary>
        public bool ShouldAuditTable(string tableName)
        {
            if (tableName == null) return false;
            if (ExcludeTables.Contains(tableName)) return false;
            return IncludeTables.Count == 0 || IncludeTables.Contains(tableName);
        }

        /// <summary>Returns <c>true</c> when the field should be audited.</summary>
        public bool ShouldAuditField(string tableName, string fieldName)
        {
            if (ExcludeFields.Count == 0) return true;
            return !ExcludeFields.Contains(fieldName)
                && !ExcludeFields.Contains(tableName + "." + fieldName);
        }
    }
}
