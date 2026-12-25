using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AuditFlow
{
    /// <summary>
    /// Behavior of <see cref="BufferedAuditStore"/> when the queue is full.
    /// </summary>
    public enum BufferedAuditOverflowMode
    {
        /// <summary>Block (or await) until capacity becomes available (default).</summary>
        Wait = 0,

        /// <summary>Discard the incoming entry and increment <see cref="BufferedAuditStore.DroppedCount"/>.</summary>
        DropNewest = 1,

        /// <summary>Throw <see cref="InvalidOperationException"/>.</summary>
        Throw = 2
    }

    /// <summary>
    /// Configuration for <see cref="BufferedAuditStore"/>.
    /// </summary>
    public sealed class BufferedAuditStoreOptions
    {
        private int _batchSize = 100;
        private int _maxQueueCapacity = 10_000;
        private TimeSpan _flushInterval = TimeSpan.FromSeconds(1);
        private TimeSpan _disposeTimeout = TimeSpan.FromSeconds(30);

        /// <summary>Maximum number of entries written per inner batch. Range 1..10000. Default: 100.</summary>
        public int BatchSize
        {
            get => _batchSize;
            set => _batchSize = value < 1 ? 1 : (value > 10_000 ? 10_000 : value);
        }

        /// <summary>Maximum number of queued (unflushed) entries. Minimum 1. Default: 10000.</summary>
        public int MaxQueueCapacity
        {
            get => _maxQueueCapacity;
            set => _maxQueueCapacity = value < 1 ? 1 : value;
        }

        /// <summary>Interval between background flushes. Minimum 10 ms. Default: 1 second.</summary>
        public TimeSpan FlushInterval
        {
            get => _flushInterval;
            set => _flushInterval = value < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : value;
        }

        /// <summary>Maximum time spent draining pending entries on dispose. Default: 30 seconds.</summary>
        public TimeSpan DisposeTimeout
        {
            get => _disposeTimeout;
            set => _disposeTimeout = value < TimeSpan.Zero ? TimeSpan.Zero : value;
        }

        /// <summary>Queue overflow behavior. Default: <see cref="BufferedAuditOverflowMode.Wait"/>.</summary>
        public BufferedAuditOverflowMode OverflowMode { get; set; } = BufferedAuditOverflowMode.Wait;

        /// <summary>
        /// Callback invoked when a background flush fails. The failed batch is retained and retried on the next flush.
        /// </summary>
        public Action<Exception, IReadOnlyList<AuditEntry>>? OnFlushError { get; set; }
    }

    /// <summary>
    /// Write-behind decorator that queues entries in a bounded in-memory buffer and flushes them to an inner store
    /// in batches from a background loop. Saves return once the entry is queued; <see cref="AuditEntry.Id"/> is
    /// assigned only after the flush. Reads are delegated to the inner store and do not include unflushed entries.
    /// Failed batches are retained and retried, so entries are not lost while the process is alive.
    /// </summary>
    public sealed class BufferedAuditStore : IAuditStore, IDisposable
#if NET8_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
        , IAsyncDisposable
#endif
    {
        private const string DiagnosticsName = nameof(BufferedAuditStore);

        private readonly IAuditStore _inner;
        private readonly BufferedAuditStoreOptions _options;
        private readonly ConcurrentQueue<AuditEntry> _queue = new ConcurrentQueue<AuditEntry>();
        private readonly SemaphoreSlim _capacity;
        private readonly SemaphoreSlim _signal = new SemaphoreSlim(0, int.MaxValue);
        private readonly SemaphoreSlim _flushLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly CancellationTokenSource _drainCancel = new CancellationTokenSource();
        private readonly Task _loop;
        private readonly object _lifecycleLock = new object();
        private int _activeWriters;
        private TaskCompletionSource<bool>? _writersDrained;
        private List<AuditEntry>? _retryBatch;
        private long _dropped;
        private int _disposed;

        /// <summary>Creates the store and starts the background flush loop.</summary>
        public BufferedAuditStore(IAuditStore inner, BufferedAuditStoreOptions? options = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _options = options ?? new BufferedAuditStoreOptions();
            _capacity = new SemaphoreSlim(_options.MaxQueueCapacity, _options.MaxQueueCapacity);
            _loop = Task.Run(RunFlushLoopAsync);
        }

        /// <summary>Inner store receiving flushed batches.</summary>
        public IAuditStore Inner => _inner;

        /// <summary>Approximate number of entries waiting to be flushed (including a retained failed batch).</summary>
        public int PendingCount => _options.MaxQueueCapacity - _capacity.CurrentCount;

        /// <summary>Number of entries discarded by <see cref="BufferedAuditOverflowMode.DropNewest"/>.</summary>
        public long DroppedCount => Interlocked.Read(ref _dropped);

        // ─── Writes ───────────────────────────────────────────────

        /// <inheritdoc />
        public void Save(AuditEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            EnterWriter();
            try
            {
                if (!_capacity.Wait(0))
                {
                    if (!HandleOverflow()) return;
                    Signal();
                    try
                    {
                        _capacity.Wait(_stop.Token);
                    }
                    catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
                    {
                        throw new ObjectDisposedException(nameof(BufferedAuditStore));
                    }
                    catch (ObjectDisposedException)
                    {
                        throw new ObjectDisposedException(nameof(BufferedAuditStore));
                    }
                }
                Enqueue(entry);
            }
            finally
            {
                ExitWriter();
            }
        }

        /// <inheritdoc />
        public async Task SaveAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            EnterWriter();
            try
            {
                if (!_capacity.Wait(0))
                {
                    if (!HandleOverflow()) return;
                    Signal();
                    try
                    {
                        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token))
                        {
                            await _capacity.WaitAsync(linked.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0 && !cancellationToken.IsCancellationRequested)
                    {
                        throw new ObjectDisposedException(nameof(BufferedAuditStore));
                    }
                    catch (ObjectDisposedException)
                    {
                        throw new ObjectDisposedException(nameof(BufferedAuditStore));
                    }
                }
                Enqueue(entry);
            }
            finally
            {
                ExitWriter();
            }
        }

        /// <inheritdoc />
        public void SaveBatch(IEnumerable<AuditEntry> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            foreach (var entry in entries)
            {
                if (entry != null) Save(entry);
            }
        }

        /// <inheritdoc />
        public async Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            foreach (var entry in entries)
            {
                if (entry != null) await SaveAsync(entry, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Writes every entry queued at the time of the call to the inner store. Throws when the inner store fails;
        /// the failed batch is retained for the next flush.
        /// </summary>
        public Task FlushAsync(CancellationToken cancellationToken = default)
        {
            return FlushCoreAsync(throwOnError: true, cancellationToken);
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

        // ─── Lifetime ─────────────────────────────────────────────

        /// <summary>
        /// Stops the background loop and drains pending entries, waiting at most
        /// <see cref="BufferedAuditStoreOptions.DisposeTimeout"/>. The inner store is not disposed.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // Run the drain on the thread pool so a captured synchronization context cannot deadlock it.
            Task.Run(() => StopAndDrainAsync()).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Asynchronously stops the background loop and drains pending entries, waiting at most
        /// <see cref="BufferedAuditStoreOptions.DisposeTimeout"/>. The inner store is not disposed.
        /// </summary>
        public Task DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return Task.CompletedTask;
            return StopAndDrainAsync();
        }

#if NET8_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
        /// <summary>
        /// Explicit <c>IAsyncDisposable</c> implementation (enables <c>await using</c>). Delegates to the public
        /// <see cref="DisposeAsync"/> method, whose <see cref="Task"/> return type is unchanged for compatibility.
        /// </summary>
        ValueTask IAsyncDisposable.DisposeAsync() => new ValueTask(DisposeAsync());
#endif

        private async Task StopAndDrainAsync()
        {
            Task? waitWriters = null;
            lock (_lifecycleLock)
            {
                if (_activeWriters > 0)
                {
                    _writersDrained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    waitWriters = _writersDrained.Task;
                }
            }

            _stop.Cancel();

            if (waitWriters != null)
            {
                await Task.WhenAny(waitWriters, Task.Delay(_options.DisposeTimeout)).ConfigureAwait(false);
            }

            if (_options.DisposeTimeout == TimeSpan.Zero)
            {
                _drainCancel.Cancel();
            }
            else
            {
                _drainCancel.CancelAfter(_options.DisposeTimeout);
            }

            try
            {
                await Task.WhenAny(_loop, Task.Delay(_options.DisposeTimeout)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            if (!_drainCancel.IsCancellationRequested)
            {
                try
                {
                    var flushResult = await FlushCoreAsync(throwOnError: false, _drainCancel.Token).ConfigureAwait(false);
                    if (!flushResult)
                    {
                        ReportUnflushed(new InvalidOperationException("One or more buffered audit batches failed to flush during dispose."));
                    }
                }
                catch (OperationCanceledException)
                {
                    ReportUnflushed(new OperationCanceledException("Buffered audit drain timed out during dispose."));
                }
            }
            else
            {
                ReportUnflushed(new OperationCanceledException("Buffered audit drain timed out during dispose."));
            }

            // Dispose cancellation tokens only once no active writers remain.
            bool noActiveWriters;
            lock (_lifecycleLock)
            {
                noActiveWriters = _activeWriters == 0;
            }
            if (noActiveWriters)
            {
                _stop.Dispose();
                _drainCancel.Dispose();
                _capacity.Dispose();
                _signal.Dispose();
                _flushLock.Dispose();
            }
        }

        private void EnterWriter()
        {
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(BufferedAuditStore));
                _activeWriters++;
            }
        }

        private void ExitWriter()
        {
            TaskCompletionSource<bool>? drained = null;
            lock (_lifecycleLock)
            {
                _activeWriters--;
                if (_activeWriters == 0 && _writersDrained != null)
                {
                    drained = _writersDrained;
                    _writersDrained = null;
                }
            }
            drained?.TrySetResult(true);
        }

        // ─── Internals ────────────────────────────────────────────

        private void Enqueue(AuditEntry entry)
        {
            _queue.Enqueue(entry);
            if (_queue.Count >= _options.BatchSize) Signal();
        }

        private bool HandleOverflow()
        {
            switch (_options.OverflowMode)
            {
                case BufferedAuditOverflowMode.DropNewest:
                    Interlocked.Increment(ref _dropped);
                    AuditDiagnostics.RecordEntriesDropped(DiagnosticsName, 1);
                    return false;
                case BufferedAuditOverflowMode.Throw:
                    throw new InvalidOperationException(
                        "The audit buffer is full (capacity " + _options.MaxQueueCapacity + ").");
                default:
                    return true;
            }
        }

        private void Signal()
        {
            if (_signal.CurrentCount == 0) _signal.Release();
        }

        private async Task RunFlushLoopAsync()
        {
            var token = _stop.Token;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _signal.WaitAsync(_options.FlushInterval, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    await FlushCoreAsync(throwOnError: false, _drainCancel.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Errors are reported through OnFlushError; the loop must keep running.
                }
            }
        }

        private async Task<bool> FlushCoreAsync(bool throwOnError, CancellationToken cancellationToken)
        {
            await _flushLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Bound the drain to what is queued now so continuous producers cannot starve the caller.
                int budget = _queue.Count + (_retryBatch?.Count ?? 0);
                while (budget > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var batch = _retryBatch;
                    if (batch == null)
                    {
                        batch = new List<AuditEntry>(Math.Min(_options.BatchSize, budget));
                        while (batch.Count < _options.BatchSize && _queue.TryDequeue(out var entry))
                        {
                            batch.Add(entry);
                        }
                        if (batch.Count == 0) break;
                        _retryBatch = batch;
                    }

                    var started = AuditDiagnostics.GetTimestamp();
                    try
                    {
                        using (AuditDiagnostics.StartActivity("Flush", DiagnosticsName))
                        {
                            await _inner.SaveBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                        }
                        AuditDiagnostics.RecordBatchDuration(DiagnosticsName, AuditDiagnostics.GetElapsed(started));
                        AuditDiagnostics.RecordEntriesSaved(DiagnosticsName, batch.Count);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AuditDiagnostics.RecordFlushError(DiagnosticsName);
                        _options.OnFlushError?.Invoke(ex, batch.AsReadOnly());
                        if (throwOnError) throw;
                        return false;
                    }

                    _retryBatch = null;
                    _capacity.Release(batch.Count);
                    budget -= batch.Count;
                }
                return true;
            }
            finally
            {
                _flushLock.Release();
            }
        }

        private void ReportUnflushed(Exception reason)
        {
            var handler = _options.OnFlushError;
            if (handler == null) return;

            var remaining = new List<AuditEntry>();
            if (_retryBatch != null) remaining.AddRange(_retryBatch);
            remaining.AddRange(_queue.ToArray());
            if (remaining.Count > 0) handler(reason, remaining.AsReadOnly());
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(BufferedAuditStore));
        }
    }
}
