using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AuditFlow
{
    /// <summary>
    /// Thread-safe in-memory store for tests, prototyping and short-lived processes. Transactional overloads
    /// ignore the supplied connection and transaction (they are never touched or disposed).
    /// </summary>
    public sealed class InMemoryAuditStore : ITransactionalAuditStore, IAuditRetentionStore
    {
        private readonly object _sync = new object();
        private readonly List<AuditEntry> _entries = new List<AuditEntry>();
        private long _nextId;

        /// <summary>Snapshot of all stored entries in insertion order.</summary>
        public IReadOnlyList<AuditEntry> Entries
        {
            get
            {
                lock (_sync) return _entries.ToArray();
            }
        }

        /// <summary>Number of stored entries.</summary>
        public int Count
        {
            get
            {
                lock (_sync) return _entries.Count;
            }
        }

        /// <summary>Removes all stored entries.</summary>
        public void Clear()
        {
            lock (_sync) _entries.Clear();
        }

        /// <inheritdoc />
        public void EnsureCreated()
        {
        }

        /// <inheritdoc />
        public Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public void Save(AuditEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            lock (_sync) Append(entry);
        }

        /// <inheritdoc />
        public Task SaveAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Save(entry);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public void SaveBatch(IEnumerable<AuditEntry> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            var list = entries.Where(e => e != null).ToList();
            lock (_sync)
            {
                foreach (var entry in list) Append(entry);
            }
        }

        /// <inheritdoc />
        public Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SaveBatch(entries);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public void Save(IDbConnection connection, IDbTransaction? transaction, AuditEntry entry) => Save(entry);

        /// <inheritdoc />
        public Task SaveAsync(IDbConnection connection, IDbTransaction? transaction, AuditEntry entry, CancellationToken cancellationToken = default)
            => SaveAsync(entry, cancellationToken);

        /// <inheritdoc />
        public void SaveBatch(IDbConnection connection, IDbTransaction? transaction, IEnumerable<AuditEntry> entries) => SaveBatch(entries);

        /// <inheritdoc />
        public Task SaveBatchAsync(IDbConnection connection, IDbTransaction? transaction, IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
            => SaveBatchAsync(entries, cancellationToken);

        /// <inheritdoc />
        public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey)
        {
            lock (_sync)
            {
                return NewestFirst(_entries.Where(e =>
                        string.Equals(e.TableName, tableName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(e.PrimaryKey, primaryKey, StringComparison.Ordinal)))
                    .ToArray();
            }
        }

        /// <inheritdoc />
        public Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(GetHistory(tableName, primaryKey));
        }

        /// <inheritdoc />
        public IReadOnlyList<AuditEntry> GetTableHistory(string tableName, int top = 100)
        {
            if (top <= 0) return Array.Empty<AuditEntry>();
            lock (_sync)
            {
                return NewestFirst(_entries.Where(e => string.Equals(e.TableName, tableName, StringComparison.OrdinalIgnoreCase)))
                    .Take(top)
                    .ToArray();
            }
        }

        /// <inheritdoc />
        public Task<IReadOnlyList<AuditEntry>> GetTableHistoryAsync(string tableName, int top = 100, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(GetTableHistory(tableName, top));
        }

        /// <inheritdoc />
        public Task<PagedAuditResult<AuditEntry>> QueryAsync(AuditQueryFilter filter, CancellationToken cancellationToken = default)
        {
            if (filter == null) throw new ArgumentNullException(nameof(filter));
            filter.ValidateCursor();
            cancellationToken.ThrowIfCancellationRequested();

            if (filter.IsKeyset)
            {
                AuditEntry[] window;
                lock (_sync)
                {
                    window = NewestFirst(_entries.Where(e => filter.Matches(e) && filter.IsAfterCursor(e)))
                        .Take(filter.PageSize + 1)
                        .ToArray();
                }
                bool hasMore = window.Length > filter.PageSize;
                var items = hasMore ? window.Take(filter.PageSize).ToArray() : window;
                return Task.FromResult(new PagedAuditResult<AuditEntry>(items, items.Length, filter.Page, filter.PageSize, hasMore));
            }

            AuditEntry[] matches;
            lock (_sync)
            {
                matches = NewestFirst(_entries.Where(filter.Matches)).ToArray();
            }

            var page = matches.Skip(filter.Skip).Take(filter.PageSize).ToArray();
            return Task.FromResult(new PagedAuditResult<AuditEntry>(page, matches.Length, filter.Page, filter.PageSize));
        }

        /// <inheritdoc />
        public Task<int> PruneOlderThanAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
        {
            if (batchSize < 1) throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be at least 1.");
            var cutoff = cutoffUtc.Kind == DateTimeKind.Local ? cutoffUtc.ToUniversalTime() : cutoffUtc;

            int total = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int removed;
                lock (_sync)
                {
                    removed = 0;
                    for (int i = 0; i < _entries.Count && removed < batchSize;)
                    {
                        if (_entries[i].TimestampUtc < cutoff)
                        {
                            _entries.RemoveAt(i);
                            removed++;
                        }
                        else
                        {
                            i++;
                        }
                    }
                }
                total += removed;
                if (removed < batchSize) break;
            }
            return Task.FromResult(total);
        }

        private void Append(AuditEntry entry)
        {
            entry.Id = ++_nextId;
            _entries.Add(entry);
        }

        private static IEnumerable<AuditEntry> NewestFirst(IEnumerable<AuditEntry> source)
        {
            return source.OrderByDescending(e => e.TimestampUtc).ThenByDescending(e => e.Id);
        }
    }
}
