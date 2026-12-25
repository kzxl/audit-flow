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

        /// <summary>Number of rows to skip for the current page.</summary>
        public int Skip => (int)Math.Min(int.MaxValue, ((long)_page - 1) * _pageSize);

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

        /// <summary><c>true</c> when further pages exist after this one.</summary>
        public bool HasMore => Page < TotalPages;
    }
}
