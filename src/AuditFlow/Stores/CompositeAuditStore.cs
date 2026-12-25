using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AuditFlow
{
    /// <summary>
    /// Fans out writes to several stores in order. Reads are served by the first (primary) store, and
    /// <see cref="AuditEntry.Id"/> reflects the identifier assigned by the primary store.
    /// </summary>
    /// <remarks>
    /// In strict mode (default) the first failure is rethrown and later stores are not written.
    /// In best-effort mode every store is attempted, failures are reported to the error callback, and an
    /// <see cref="AggregateException"/> is thrown only when every store failed.
    /// </remarks>
    public sealed class CompositeAuditStore : IAuditStore
    {
        private readonly IAuditStore[] _stores;
        private readonly bool _bestEffort;
        private readonly Action<IAuditStore, Exception>? _onError;

        /// <summary>Creates the composite store.</summary>
        /// <param name="stores">Target stores; the first one is the primary store used for reads.</param>
        /// <param name="bestEffort">When <c>true</c>, failures of individual stores do not stop the fan-out.</param>
        /// <param name="onError">Optional callback for failures swallowed in best-effort mode.</param>
        public CompositeAuditStore(IEnumerable<IAuditStore> stores, bool bestEffort = false, Action<IAuditStore, Exception>? onError = null)
        {
            if (stores == null) throw new ArgumentNullException(nameof(stores));
            _stores = stores.Where(s => s != null).ToArray();
            if (_stores.Length == 0) throw new ArgumentException("At least one store is required.", nameof(stores));
            _bestEffort = bestEffort;
            _onError = onError;
        }

        /// <summary>Creates a strict composite store.</summary>
        public CompositeAuditStore(params IAuditStore[] stores)
            : this((IEnumerable<IAuditStore>)stores)
        {
        }

        /// <summary>Target stores in write order.</summary>
        public IReadOnlyList<IAuditStore> Stores => _stores;

        /// <summary><c>true</c> when running in best-effort mode.</summary>
        public bool BestEffort => _bestEffort;

        private IAuditStore Primary => _stores[0];

        /// <inheritdoc />
        public void EnsureCreated() => FanOut(s => s.EnsureCreated());

        /// <inheritdoc />
        public Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
            => FanOutAsync(s => s.EnsureCreatedAsync(cancellationToken), cancellationToken);

        /// <inheritdoc />
        public void Save(AuditEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            var ids = new IdTracker(new[] { entry });
            FanOut(s => { ids.BeforeStore(); s.Save(entry); ids.AfterStore(s == Primary); });
            ids.Restore();
        }

        /// <inheritdoc />
        public async Task SaveAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            var ids = new IdTracker(new[] { entry });
            await FanOutAsync(async s =>
            {
                ids.BeforeStore();
                await s.SaveAsync(entry, cancellationToken).ConfigureAwait(false);
                ids.AfterStore(s == Primary);
            }, cancellationToken).ConfigureAwait(false);
            ids.Restore();
        }

        /// <inheritdoc />
        public void SaveBatch(IEnumerable<AuditEntry> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            var list = entries.Where(e => e != null).ToArray();
            if (list.Length == 0) return;
            var ids = new IdTracker(list);
            FanOut(s => { ids.BeforeStore(); s.SaveBatch(list); ids.AfterStore(s == Primary); });
            ids.Restore();
        }

        /// <inheritdoc />
        public async Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            var list = entries.Where(e => e != null).ToArray();
            if (list.Length == 0) return;
            var ids = new IdTracker(list);
            await FanOutAsync(async s =>
            {
                ids.BeforeStore();
                await s.SaveBatchAsync(list, cancellationToken).ConfigureAwait(false);
                ids.AfterStore(s == Primary);
            }, cancellationToken).ConfigureAwait(false);
            ids.Restore();
        }

        /// <inheritdoc />
        public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey) => Primary.GetHistory(tableName, primaryKey);

        /// <inheritdoc />
        public Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default)
            => Primary.GetHistoryAsync(tableName, primaryKey, cancellationToken);

        /// <inheritdoc />
        public IReadOnlyList<AuditEntry> GetTableHistory(string tableName, int top = 100) => Primary.GetTableHistory(tableName, top);

        /// <inheritdoc />
        public Task<IReadOnlyList<AuditEntry>> GetTableHistoryAsync(string tableName, int top = 100, CancellationToken cancellationToken = default)
            => Primary.GetTableHistoryAsync(tableName, top, cancellationToken);

        /// <inheritdoc />
        public Task<PagedAuditResult<AuditEntry>> QueryAsync(AuditQueryFilter filter, CancellationToken cancellationToken = default)
            => Primary.QueryAsync(filter, cancellationToken);

        private void FanOut(Action<IAuditStore> action)
        {
            List<Exception>? errors = null;
            foreach (var store in _stores)
            {
                try
                {
                    action(store);
                }
                catch (Exception ex) when (_bestEffort)
                {
                    (errors ??= new List<Exception>()).Add(ex);
                    _onError?.Invoke(store, ex);
                }
            }
            ThrowIfAllFailed(errors);
        }

        private async Task FanOutAsync(Func<IAuditStore, Task> action, CancellationToken cancellationToken)
        {
            List<Exception>? errors = null;
            foreach (var store in _stores)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await action(store).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (_bestEffort)
                {
                    (errors ??= new List<Exception>()).Add(ex);
                    _onError?.Invoke(store, ex);
                }
            }
            ThrowIfAllFailed(errors);
        }

        private void ThrowIfAllFailed(List<Exception>? errors)
        {
            if (errors != null && errors.Count == _stores.Length)
                throw new AggregateException("All audit stores failed.", errors);
        }

        /// <summary>Keeps the primary store's identifiers on the entries after secondary stores overwrite them.</summary>
        private sealed class IdTracker
        {
            private readonly AuditEntry[] _entries;
            private readonly long[] _original;
            private long[]? _primary;

            public IdTracker(AuditEntry[] entries)
            {
                _entries = entries;
                _original = entries.Select(e => e.Id).ToArray();
            }

            public void BeforeStore()
            {
                for (int i = 0; i < _entries.Length; i++) _entries[i].Id = _original[i];
            }

            public void AfterStore(bool isPrimary)
            {
                if (isPrimary) _primary = _entries.Select(e => e.Id).ToArray();
            }

            public void Restore()
            {
                var ids = _primary;
                if (ids == null) return;
                for (int i = 0; i < _entries.Length; i++) _entries[i].Id = ids[i];
            }
        }
    }
}
