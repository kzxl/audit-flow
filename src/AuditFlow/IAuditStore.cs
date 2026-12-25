using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace AuditFlow
{
    /// <summary>
    /// Persistence contract for audit entries.
    /// </summary>
    public interface IAuditStore
    {
        /// <summary>Creates the underlying storage structures when they do not exist.</summary>
        void EnsureCreated();

        /// <summary>Creates the underlying storage structures when they do not exist.</summary>
        Task EnsureCreatedAsync(CancellationToken cancellationToken = default);

        /// <summary>Persists a single entry and assigns <see cref="AuditEntry.Id"/>.</summary>
        void Save(AuditEntry entry);

        /// <summary>Persists a single entry and assigns <see cref="AuditEntry.Id"/>.</summary>
        Task SaveAsync(AuditEntry entry, CancellationToken cancellationToken = default);

        /// <summary>Persists several entries atomically where the store supports it.</summary>
        void SaveBatch(IEnumerable<AuditEntry> entries);

        /// <summary>Persists several entries atomically where the store supports it.</summary>
        Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default);

        /// <summary>Returns the history of one record, newest first.</summary>
        IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey);

        /// <summary>Returns the history of one record, newest first.</summary>
        Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default);

        /// <summary>Returns the most recent entries of a table, newest first.</summary>
        IReadOnlyList<AuditEntry> GetTableHistory(string tableName, int top = 100);

        /// <summary>Returns the most recent entries of a table, newest first.</summary>
        Task<IReadOnlyList<AuditEntry>> GetTableHistoryAsync(string tableName, int top = 100, CancellationToken cancellationToken = default);

        /// <summary>Returns one page of entries matching the filter, newest first.</summary>
        Task<PagedAuditResult<AuditEntry>> QueryAsync(AuditQueryFilter filter, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// An <see cref="IAuditStore"/> that can enlist in a caller-owned connection and transaction so that audit rows
    /// commit or roll back together with the business change. Implementations must never commit, roll back, or
    /// dispose the caller's transaction, and must never dispose the caller's connection. A connection that is
    /// passed in closed may be opened for the duration of the call and is closed again before returning.
    /// </summary>
    public interface ITransactionalAuditStore : IAuditStore
    {
        /// <summary>Persists an entry using the caller's connection and optional transaction.</summary>
        void Save(IDbConnection connection, IDbTransaction? transaction, AuditEntry entry);

        /// <summary>Persists an entry using the caller's connection and optional transaction.</summary>
        Task SaveAsync(IDbConnection connection, IDbTransaction? transaction, AuditEntry entry, CancellationToken cancellationToken = default);

        /// <summary>Persists entries using the caller's connection and optional transaction.</summary>
        void SaveBatch(IDbConnection connection, IDbTransaction? transaction, IEnumerable<AuditEntry> entries);

        /// <summary>Persists entries using the caller's connection and optional transaction.</summary>
        Task SaveBatchAsync(IDbConnection connection, IDbTransaction? transaction, IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Optional capability of an <see cref="IAuditStore"/> that can delete entries older than a retention cutoff.
    /// </summary>
    public interface IAuditRetentionStore
    {
        /// <summary>
        /// Deletes every entry whose <see cref="AuditEntry.TimestampUtc"/> is strictly earlier than
        /// <paramref name="cutoffUtc"/>, in chunks of at most <paramref name="batchSize"/> entries so that locks and
        /// log growth stay bounded. Field-level detail rows are deleted before their header rows.
        /// </summary>
        /// <param name="cutoffUtc">Exclusive UTC cutoff.</param>
        /// <param name="batchSize">Maximum number of entries deleted per chunk (minimum 1).</param>
        /// <param name="cancellationToken">Cancellation token; chunks already deleted stay deleted.</param>
        /// <returns>The total number of entries deleted.</returns>
        Task<int> PruneOlderThanAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default);
    }
}
