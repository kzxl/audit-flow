using System;
using System.Collections.Generic;

namespace AuditFlow
{
    /// <summary>
    /// Filter and paging criteria for <see cref="IAuditStore.QueryAsync"/>. All criteria are optional and combined with AND.
    /// </summary>
    public sealed class AuditQueryFilter
    {
        /// <summary>Default page size.</summary>
        public const int DefaultPageSize = 50;

        /// <summary>Maximum page size.</summary>
        public const int MaxPageSize = 500;

        private int _page = 1;
        private int _pageSize = DefaultPageSize;

        /// <summary>Exact tenant identifier match.</summary>
        public string? TenantId { get; set; }

        /// <summary>Exact table name match.</summary>
        public string? TableName { get; set; }

        /// <summary>Exact primary key match.</summary>
        public string? PrimaryKey { get; set; }

        /// <summary>Exact actor identifier match.</summary>
        public string? ActorId { get; set; }

        /// <summary>Operation type match.</summary>
        public AuditAction? Action { get; set; }

        /// <summary>Inclusive lower bound on <see cref="AuditEntry.TimestampUtc"/>.</summary>
        public DateTime? FromUtc { get; set; }

        /// <summary>Exclusive upper bound on <see cref="AuditEntry.TimestampUtc"/>.</summary>
        public DateTime? ToUtc { get; set; }

        /// <summary>Exact correlation identifier match.</summary>
        public string? CorrelationId { get; set; }

        /// <summary>One-based page number. Values below 1 are clamped to 1.</summary>
        public int Page
        {
            get => _page;
            set => _page = value < 1 ? 1 : value;
        }

        /// <summary>Page size, clamped to the range 1..<see cref="MaxPageSize"/>.</summary>
        public int PageSize
        {
            get => _pageSize;
            set => _pageSize = value < 1 ? 1 : (value > MaxPageSize ? MaxPageSize : value);
        }

        /// <summary>
        /// Keyset cursor: <see cref="AuditEntry.TimestampUtc"/> of the last entry of the previous page. Must be set
        /// together with <see cref="AfterId"/>. When both are set, the query returns entries strictly older than the
        /// cursor (ordered by <c>TimestampUtc DESC, Id DESC</c>), ignores <see cref="Page"/>, and does not compute
        /// a total count.
        /// </summary>
        public DateTime? AfterTimestampUtc { get; set; }

        /// <summary>
        /// Keyset cursor: <see cref="AuditEntry.Id"/> of the last entry of the previous page. Must be set together
        /// with <see cref="AfterTimestampUtc"/>.
        /// </summary>
        public long? AfterId { get; set; }

        /// <summary><c>true</c> when both keyset cursor fields are set.</summary>
        public bool IsKeyset => AfterTimestampUtc.HasValue && AfterId.HasValue;

        /// <summary>Number of rows to skip for the current page.</summary>
        public int Skip => (int)Math.Min(int.MaxValue, ((long)_page - 1) * _pageSize);

        /// <summary>
        /// Throws <see cref="ArgumentException"/> when only one of <see cref="AfterTimestampUtc"/> and
        /// <see cref="AfterId"/> is set.
        /// </summary>
        public void ValidateCursor()
        {
            if (AfterTimestampUtc.HasValue != AfterId.HasValue)
                throw new ArgumentException("AfterTimestampUtc and AfterId must be provided together.");
        }

        /// <summary>
        /// Returns <c>true</c> when the entry sorts strictly after the keyset cursor in <c>TimestampUtc DESC, Id DESC</c>
        /// order (that is, it belongs to a following page). Always <c>true</c> when no cursor is set.
        /// </summary>
        public bool IsAfterCursor(AuditEntry entry)
        {
            if (entry == null) return false;
            if (!IsKeyset) return true;
            var after = NormalizeUtc(AfterTimestampUtc!.Value);
            var timestamp = NormalizeUtc(entry.TimestampUtc);
            return timestamp < after || (timestamp == after && entry.Id < AfterId!.Value);
        }

        private static DateTime NormalizeUtc(DateTime value)
        {
            return value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        /// <summary>Returns <c>true</c> when the entry satisfies every non-null criterion.</summary>
        public bool Matches(AuditEntry entry)
        {
            if (entry == null) return false;
            if (TenantId != null && !string.Equals(entry.TenantId, TenantId, StringComparison.Ordinal)) return false;
            if (TableName != null && !string.Equals(entry.TableName, TableName, StringComparison.OrdinalIgnoreCase)) return false;
            if (PrimaryKey != null && !string.Equals(entry.PrimaryKey, PrimaryKey, StringComparison.Ordinal)) return false;
            if (ActorId != null && !string.Equals(entry.ActorId, ActorId, StringComparison.Ordinal)) return false;
            if (Action.HasValue && entry.Action != Action.Value) return false;
            if (FromUtc.HasValue && entry.TimestampUtc < FromUtc.Value) return false;
            if (ToUtc.HasValue && entry.TimestampUtc >= ToUtc.Value) return false;
            if (CorrelationId != null && !string.Equals(entry.CorrelationId, CorrelationId, StringComparison.Ordinal)) return false;
            return true;
        }
    }

    /// <summary>
    /// One page of query results.
    /// </summary>
    /// <typeparam name="T">Item type.</typeparam>
    public sealed class PagedAuditResult<T>
    {
        private readonly bool? _hasMore;

        /// <summary>
        /// Creates a keyset page whose continuation is known explicitly instead of being derived from
        /// <see cref="TotalCount"/> (keyset queries do not compute a total count).
        /// </summary>
        public PagedAuditResult(IReadOnlyList<T> items, int totalCount, int page, int pageSize, bool hasMore)
            : this(items, totalCount, page, pageSize)
        {
            _hasMore = hasMore;
        }

        /// <summary>Creates a page.</summary>
        public PagedAuditResult(IReadOnlyList<T> items, int totalCount, int page, int pageSize)
        {
            Items = items ?? throw new ArgumentNullException(nameof(items));
            TotalCount = totalCount < 0 ? 0 : totalCount;
            Page = page < 1 ? 1 : page;
            PageSize = pageSize < 1 ? 1 : pageSize;
        }

        /// <summary>Items on this page.</summary>
        public IReadOnlyList<T> Items { get; }

        /// <summary>Total number of matching items across all pages.</summary>
        public int TotalCount { get; }

        /// <summary>One-based page number.</summary>
        public int Page { get; }

        /// <summary>Page size used for this query.</summary>
        public int PageSize { get; }

        /// <summary>Total number of pages.</summary>
        public int TotalPages => (int)((TotalCount + (long)PageSize - 1) / PageSize);

        /// <summary>
        /// <c>true</c> when further pages exist after this one. For keyset pages this is determined by fetching one
        /// extra row; otherwise it is derived from <see cref="TotalCount"/>.
        /// </summary>
        public bool HasMore => _hasMore ?? Page < TotalPages;
    }
}
