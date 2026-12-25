using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using AuditFlow.Internal;

namespace AuditFlow
{
    /// <summary>
    /// Unit-of-work style entry point: tracks entities, detects changes, applies the actor/enricher pipeline
    /// and saves pending entries to an <see cref="IAuditStore"/>. Instances are not thread-safe.
    /// </summary>
    /// <example>
    /// <code>
    /// using var audit = new AuditContext(store, options);
    /// audit.Track(entity);          // capture baseline
    /// entity.Status = "Closed";     // mutate
    /// await audit.SaveChangesAsync(cancellationToken); // detects and saves the update
    /// </code>
    /// </example>
    public sealed class AuditContext : IDisposable
    {
        private readonly List<AuditEntry> _pending = new List<AuditEntry>();
        private readonly Dictionary<object, AuditSnapshot> _tracked = new Dictionary<object, AuditSnapshot>(ReferenceComparer.Instance);
        private readonly List<object> _trackedOrder = new List<object>();
        private readonly HashSet<object> _prepared = new HashSet<object>(ReferenceComparer.Instance);
        private bool _disposed;

        /// <summary>Creates a context.</summary>
        /// <param name="store">Destination store.</param>
        /// <param name="options">Options; a default instance is used when <c>null</c>.</param>
        public AuditContext(IAuditStore store, AuditOptions? options = null)
        {
            Store = store ?? throw new ArgumentNullException(nameof(store));
            Options = options ?? new AuditOptions();
        }

        /// <summary>Destination store.</summary>
        public IAuditStore Store { get; }

        /// <summary>Options used for detection and the save pipeline.</summary>
        public AuditOptions Options { get; }

        /// <summary>Actor identifier applied to entries that do not specify one. Overrides <see cref="AuditOptions.ActorProvider"/>.</summary>
        public string? ActorId { get; set; }

        /// <summary>Actor name applied to entries that do not specify one. Overrides <see cref="AuditOptions.ActorProvider"/>.</summary>
        public string? ActorName { get; set; }

        /// <summary>Tenant identifier applied to entries that do not specify one. Overrides <see cref="AuditOptions.ActorProvider"/>.</summary>
        public string? TenantId { get; set; }

        /// <summary>Correlation identifier applied to entries that do not specify one. Overrides <see cref="AuditOptions.ActorProvider"/>.</summary>
        public string? CorrelationId { get; set; }

        /// <summary>Audit reason applied to entries that do not specify one.</summary>
        public string? AuditReason { get; set; }

        /// <summary>Number of pending entries (excluding changes not yet detected on tracked entities).</summary>
        public int PendingCount => _pending.Count;

        /// <summary>Number of tracked entities.</summary>
        public int TrackedCount => _tracked.Count;

        /// <summary>
        /// Starts tracking an entity by capturing its current values as the baseline. Tracking an entity that is
        /// already tracked keeps the existing baseline.
        /// </summary>
        public AuditContext Track<T>(T entity) where T : class
        {
            ThrowIfDisposed();
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            if (_tracked.ContainsKey(entity)) return this;

            var meta = AuditTypeMetadata.Get(entity.GetType());
            _tracked.Add(entity, ChangeTracker.Snapshot(meta, entity));
            _trackedOrder.Add(entity);
            return this;
        }

        /// <summary>Tracks every non-null entity in the sequence.</summary>
        public AuditContext TrackRange<T>(IEnumerable<T> entities) where T : class
        {
            if (entities == null) throw new ArgumentNullException(nameof(entities));
            foreach (var entity in entities)
            {
                if (entity != null) Track(entity);
            }
            return this;
        }

        /// <summary>Stops tracking an entity without recording pending changes.</summary>
        /// <returns><c>true</c> when the entity was tracked.</returns>
        public bool Untrack(object entity)
        {
            if (entity == null || !_tracked.Remove(entity)) return false;
            _trackedOrder.Remove(entity);
            return true;
        }

        /// <summary>Records an insert of the entity and starts tracking it for subsequent updates.</summary>
        public AuditContext TrackInsert<T>(T entity) where T : class
        {
            ThrowIfDisposed();
            AddEntry(ChangeTracker.CreateInsert(entity, Options));
            Untrack(entity);
            return Track(entity);
        }

        /// <summary>Records a delete of the entity and stops tracking it.</summary>
        public AuditContext TrackDelete<T>(T entity) where T : class
        {
            ThrowIfDisposed();
            AddEntry(ChangeTracker.CreateDelete(entity, Options));
            Untrack(entity);
            return this;
        }

        /// <summary>Records the differences between two instances.</summary>
        public AuditContext TrackUpdate<T>(T original, T modified) where T : class
        {
            ThrowIfDisposed();
            if (original == null) throw new ArgumentNullException(nameof(original));
            if (modified == null) throw new ArgumentNullException(nameof(modified));
            return AddEntry(ChangeTracker.DetectChanges(original, modified, Options));
        }

        /// <summary>Adds a prebuilt entry. <c>null</c> is ignored.</summary>
        public AuditContext AddEntry(AuditEntry? entry)
        {
            ThrowIfDisposed();
            if (entry != null) _pending.Add(entry);
            return this;
        }

        /// <summary>
        /// Compares every tracked entity with its baseline, queues an update entry for each changed entity and
        /// moves the baseline to the current values.
        /// </summary>
        /// <returns>The number of entries queued.</returns>
        public int DetectChanges()
        {
            ThrowIfDisposed();
            int added = 0;
            foreach (var entity in _trackedOrder)
            {
                var snapshot = _tracked[entity];
                var entry = ChangeTracker.DetectChangesFromSnapshot(snapshot, entity, null, null, Options);
                if (entry == null) continue;
                _pending.Add(entry);
                _tracked[entity] = ChangeTracker.Snapshot(snapshot.Metadata, entity);
                added++;
            }
            return added;
        }

        /// <summary>Runs <see cref="DetectChanges"/> and returns a copy of the pending entries.</summary>
        public IReadOnlyList<AuditEntry> GetPendingEntries()
        {
            DetectChanges();
            return _pending.ToArray();
        }

        /// <summary>Discards pending entries and stops tracking every entity.</summary>
        public void Clear()
        {
            _pending.Clear();
            _prepared.Clear();
            _tracked.Clear();
            _trackedOrder.Clear();
        }

        /// <summary>Detects changes, runs the actor/enricher pipeline and saves pending entries.</summary>
        /// <returns>The number of entries saved.</returns>
        public int SaveChanges()
        {
            var batch = PrepareBatch();
            if (batch.Length == 0) return 0;
            Store.SaveBatch(batch);
            CompleteBatch(batch);
            return batch.Length;
        }

        /// <summary>Detects changes, runs the actor/enricher pipeline and saves pending entries.</summary>
        /// <returns>The number of entries saved.</returns>
        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var batch = PrepareBatch();
            if (batch.Length == 0) return 0;
            await Store.SaveBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            CompleteBatch(batch);
            return batch.Length;
        }

        /// <summary>
        /// Saves pending entries through the caller's connection and optional transaction. Requires the store to
        /// implement <see cref="ITransactionalAuditStore"/>. The connection and transaction are never disposed.
        /// </summary>
        public int SaveChanges(IDbConnection connection, IDbTransaction? transaction = null)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            var store = RequireTransactionalStore();
            var batch = PrepareBatch();
            if (batch.Length == 0) return 0;
            store.SaveBatch(connection, transaction, batch);
            CompleteBatch(batch);
            return batch.Length;
        }

        /// <summary>
        /// Saves pending entries through the caller's connection and optional transaction. Requires the store to
        /// implement <see cref="ITransactionalAuditStore"/>. The connection and transaction are never disposed.
        /// </summary>
        public async Task<int> SaveChangesAsync(IDbConnection connection, IDbTransaction? transaction, CancellationToken cancellationToken = default)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            var store = RequireTransactionalStore();
            var batch = PrepareBatch();
            if (batch.Length == 0) return 0;
            await store.SaveBatchAsync(connection, transaction, batch, cancellationToken).ConfigureAwait(false);
            CompleteBatch(batch);
            return batch.Length;
        }

        /// <summary>Returns the stored history of a record.</summary>
        public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey)
        {
            return Store.GetHistory(tableName, primaryKey);
        }

        /// <summary>Returns the stored history of a record.</summary>
        public Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default)
        {
            return Store.GetHistoryAsync(tableName, primaryKey, cancellationToken);
        }

        /// <summary>Discards pending entries and tracked entities. The store is not disposed.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            Clear();
            _disposed = true;
        }

        // ─── Pipeline ─────────────────────────────────────────────

        private AuditEntry[] PrepareBatch()
        {
            ThrowIfDisposed();
            DetectChanges();
            if (_pending.Count == 0) return Array.Empty<AuditEntry>();

            var batch = _pending.ToArray();
            var provider = Options.ActorProvider;
            foreach (var entry in batch)
            {
                // Pipeline runs once per entry, even if a previous save attempt failed and is retried.
                if (!_prepared.Add(entry)) continue;

                entry.ActorId ??= ActorId ?? provider?.ActorId;
                entry.ActorName ??= ActorName ?? provider?.ActorName;
                entry.TenantId ??= TenantId ?? provider?.TenantId;
                entry.CorrelationId ??= CorrelationId ?? provider?.CorrelationId;
                entry.AuditReason ??= AuditReason;

                foreach (var enricher in Options.Enrichers)
                {
                    enricher?.Enrich(entry);
                }
            }
            return batch;
        }

        private void CompleteBatch(AuditEntry[] batch)
        {
            _pending.RemoveRange(0, Math.Min(batch.Length, _pending.Count));
            foreach (var entry in batch)
            {
                _prepared.Remove(entry);
            }
        }

        private ITransactionalAuditStore RequireTransactionalStore()
        {
            return Store as ITransactionalAuditStore
                ?? throw new InvalidOperationException(
                    "The configured store '" + Store.GetType().Name + "' does not implement ITransactionalAuditStore.");
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AuditContext));
        }
    }
}
