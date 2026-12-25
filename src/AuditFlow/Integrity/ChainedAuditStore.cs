using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AuditFlow
{
    /// <summary>
    /// Configuration for <see cref="ChainedAuditStore"/>.
    /// </summary>
    public sealed class ChainedAuditStoreOptions
    {
        /// <summary>
        /// Selects the chain (stream) an entry belongs to. Default: one chain per <see cref="AuditEntry.TenantId"/>
        /// (<c>null</c> tenants share the empty-string stream). Do not return per-entity values: every stream is a
        /// separate chain with its own head and lock.
        /// </summary>
        public Func<AuditEntry, string>? StreamKeySelector { get; set; }

        /// <summary>
        /// Resolves the current head hash (the <see cref="AuditEntry.EntryHash"/> of the most recently written entry)
        /// of a stream the first time the stream is used in this process, and again after a failed write. When
        /// <c>null</c>, the newest page of the inner store is queried and the chained entry with the highest
        /// <see cref="AuditEntry.Id"/> is used. Supply an exact resolver (for example
        /// <c>SqlServerAuditStore.GetChainHeadAsync</c>) for large or busy streams.
        /// </summary>
        public Func<string, CancellationToken, Task<string?>>? HeadResolver { get; set; }
    }

    /// <summary>
    /// Decorator that seals every entry into a per-stream tamper-evidence hash chain before delegating the write to
    /// an inner store. Each entry stores the hash of its predecessor (<see cref="AuditEntry.PrevHash"/>) and its own
    /// hash (<see cref="AuditEntry.EntryHash"/>); use <see cref="AuditChainVerifier"/> to detect modified, removed,
    /// inserted or reordered entries.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Single-node only.</b> Writes to one stream are serialized with an in-process <see cref="SemaphoreSlim"/>,
    /// and the stream head is cached in memory. Several processes writing to the same stream concurrently will fork
    /// the chain. For multi-node deployments use a database-backed lock instead (for example
    /// <c>SqlServerChainedAuditStore</c>, which serializes writers with <c>sp_getapplock</c> inside the write
    /// transaction).
    /// </para>
    /// <para>
    /// Chaining is a storage concern, not an enrichment step: it runs after the actor/enricher pipeline, at the
    /// moment the write order is fixed. Entries must not be modified after they are written.
    /// </para>
    /// </remarks>
    public sealed class ChainedAuditStore : IAuditStore
    {
        private readonly IAuditStore _inner;
        private readonly IAuditIntegritySigner _signer;
        private readonly Func<AuditEntry, string> _streamKey;
        private readonly bool _defaultStreamKey;
        private readonly Func<string, CancellationToken, Task<string?>> _headResolver;
        private readonly ConcurrentDictionary<string, StreamState> _streams = new ConcurrentDictionary<string, StreamState>(StringComparer.Ordinal);

        /// <summary>Creates the decorator.</summary>
        public ChainedAuditStore(IAuditStore inner, IAuditIntegritySigner signer, ChainedAuditStoreOptions? options = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _signer = signer ?? throw new ArgumentNullException(nameof(signer));
            options ??= new ChainedAuditStoreOptions();
            _defaultStreamKey = options.StreamKeySelector == null;
            _streamKey = options.StreamKeySelector ?? new Func<AuditEntry, string>(DefaultStreamKey);
            _headResolver = options.HeadResolver ?? new Func<string, CancellationToken, Task<string?>>(ResolveHeadFromInnerAsync);
        }

        /// <summary>Inner store receiving sealed entries.</summary>
        public IAuditStore Inner => _inner;

        /// <summary>Signer used to compute entry hashes.</summary>
        public IAuditIntegritySigner Signer => _signer;

        /// <summary>Default stream key: the tenant identifier, or an empty string.</summary>
        public static string DefaultStreamKey(AuditEntry entry) => entry == null ? string.Empty : entry.TenantId ?? string.Empty;

        // ─── Writes ───────────────────────────────────────────────

        /// <inheritdoc />
        public void Save(AuditEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            SaveBatch(new[] { entry });
        }

        /// <inheritdoc />
        public Task SaveAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            return SaveBatchAsync(new[] { entry }, cancellationToken);
        }

        /// <inheritdoc />
        /// <remarks>Runs the asynchronous pipeline on the thread pool so a captured synchronization context cannot deadlock it.</remarks>
        public void SaveBatch(IEnumerable<AuditEntry> entries)
        {
            var list = Materialize(entries);
            if (list.Count == 0) return;
            Task.Run(() => SaveCoreAsync(list, CancellationToken.None)).GetAwaiter().GetResult();
        }

        /// <inheritdoc />
        public Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            var list = Materialize(entries);
            if (list.Count == 0) return Task.CompletedTask;
            return SaveCoreAsync(list, cancellationToken);
        }

        /// <summary>Forgets every cached stream head so that it is resolved again on the next write.</summary>
        public void ResetHeads()
        {
            foreach (var state in _streams.Values) state.Loaded = false;
        }

        private async Task SaveCoreAsync(List<AuditEntry> list, CancellationToken cancellationToken)
        {
            var keys = new string[list.Count];
            for (int i = 0; i < list.Count; i++) keys[i] = _streamKey(list[i]) ?? string.Empty;

            // Acquire stream locks in a deterministic order so concurrent multi-stream batches cannot deadlock.
            var ordered = keys.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var states = new List<StreamState>(ordered.Count);
            try
            {
                foreach (var key in ordered)
                {
                    var state = _streams.GetOrAdd(key, _ => new StreamState());
                    await state.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    states.Add(state);
                }

                var heads = new Dictionary<string, string?>(StringComparer.Ordinal);
                for (int i = 0; i < ordered.Count; i++)
                {
                    var state = states[i];
                    if (!state.Loaded)
                    {
                        state.Head = await _headResolver(ordered[i], cancellationToken).ConfigureAwait(false);
                        state.Loaded = true;
                    }
                    heads[ordered[i]] = state.Head;
                }

                for (int i = 0; i < list.Count; i++)
                {
                    heads[keys[i]] = AuditIntegrity.Seal(list[i], heads[keys[i]], _signer);
                }

                try
                {
                    await _inner.SaveBatchAsync(list, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // The inner write may have partially succeeded; re-resolve heads on the next write.
                    foreach (var state in states) state.Loaded = false;
                    throw;
                }

                for (int i = 0; i < ordered.Count; i++)
                {
                    states[i].Head = heads[ordered[i]];
                }
            }
            finally
            {
                for (int i = states.Count - 1; i >= 0; i--) states[i].Lock.Release();
            }
        }

        private async Task<string?> ResolveHeadFromInnerAsync(string streamKey, CancellationToken cancellationToken)
        {
            AuditEntry? head = null;
            DateTime? afterTs = null;
            long? afterId = null;

            while (true)
            {
                var filter = new AuditQueryFilter
                {
                    PageSize = AuditQueryFilter.MaxPageSize,
                    AfterTimestampUtc = afterTs,
                    AfterId = afterId
                };
                if (_defaultStreamKey && streamKey.Length > 0) filter.TenantId = streamKey;

                var page = await _inner.QueryAsync(filter, cancellationToken).ConfigureAwait(false);
                if (page.Items == null || page.Items.Count == 0) break;

                foreach (var entry in page.Items)
                {
                    if (entry == null || string.IsNullOrEmpty(entry.EntryHash)) continue;
                    if (!string.Equals(_streamKey(entry) ?? string.Empty, streamKey, StringComparison.Ordinal)) continue;
                    if (head == null || entry.Id > head.Id) head = entry;
                }

                if (head != null || page.Items.Count < filter.PageSize) break;
                var last = page.Items[page.Items.Count - 1];
                if (last == null) break;
                afterTs = last.TimestampUtc;
                afterId = last.Id;
            }

            return head?.EntryHash;
        }

        private static List<AuditEntry> Materialize(IEnumerable<AuditEntry> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            return entries.Where(e => e != null).ToList();
        }

        // ─── Reads (delegated) ────────────────────────────────────

        /// <inheritdoc />
        public void EnsureCreated() => _inner.EnsureCreated();

        /// <inheritdoc />
        public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) => _inner.EnsureCreatedAsync(cancellationToken);

        /// <inheritdoc />
        public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey) => _inner.GetHistory(tableName, primaryKey);

        /// <inheritdoc />
        public Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default)
            => _inner.GetHistoryAsync(tableName, primaryKey, cancellationToken);

        /// <inheritdoc />
        public IReadOnlyList<AuditEntry> GetTableHistory(string tableName, int top = 100) => _inner.GetTableHistory(tableName, top);

        /// <inheritdoc />
        public Task<IReadOnlyList<AuditEntry>> GetTableHistoryAsync(string tableName, int top = 100, CancellationToken cancellationToken = default)
            => _inner.GetTableHistoryAsync(tableName, top, cancellationToken);

        /// <inheritdoc />
        public Task<PagedAuditResult<AuditEntry>> QueryAsync(AuditQueryFilter filter, CancellationToken cancellationToken = default)
            => _inner.QueryAsync(filter, cancellationToken);

        private sealed class StreamState
        {
            public readonly SemaphoreSlim Lock = new SemaphoreSlim(1, 1);
            public volatile bool Loaded;
            public string? Head;
        }
    }
}
