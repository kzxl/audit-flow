using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AuditFlow.UnitTests.Infrastructure;
using Xunit;

namespace AuditFlow.UnitTests
{
    public class ReviewRegressionTests
    {
        private class ShadowBase
        {
            [AuditKey]
            public int Id { get; set; }
            public string Secret { get; set; } = string.Empty;
            public string Visible { get; set; } = string.Empty;
        }

        private sealed class ShadowDerivedIgnore : ShadowBase
        {
            [AuditIgnore]
            public new string Secret { get; set; } = string.Empty;
        }

        private sealed class HangingStore : IAuditStore
        {
            private readonly TimeSpan _delay;
            public HangingStore(TimeSpan delay) => _delay = delay;
            public void Save(AuditEntry entry) { }
            public Task SaveAsync(AuditEntry entry, CancellationToken cancellationToken = default) => Task.Delay(_delay, cancellationToken);
            public void SaveBatch(IEnumerable<AuditEntry> entries) { }
            public Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default) => Task.Delay(_delay, cancellationToken);
            public void EnsureCreated() { }
            public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey) => Array.Empty<AuditEntry>();
            public Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AuditEntry>>(Array.Empty<AuditEntry>());
            public IReadOnlyList<AuditEntry> GetTableHistory(string tableName, int top = 100) => Array.Empty<AuditEntry>();
            public Task<IReadOnlyList<AuditEntry>> GetTableHistoryAsync(string tableName, int top = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AuditEntry>>(Array.Empty<AuditEntry>());
            public Task<PagedAuditResult<AuditEntry>> QueryAsync(AuditQueryFilter filter, CancellationToken cancellationToken = default) => Task.FromResult(new PagedAuditResult<AuditEntry>(Array.Empty<AuditEntry>(), 0, 1, 10));
        }

        private sealed class AlwaysFailStore : IAuditStore
        {
            public void Save(AuditEntry entry) => throw new InvalidOperationException("down");
            public Task SaveAsync(AuditEntry entry, CancellationToken cancellationToken = default) => Task.FromException(new InvalidOperationException("down"));
            public void SaveBatch(IEnumerable<AuditEntry> entries) => throw new InvalidOperationException("down");
            public Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default) => Task.FromException(new InvalidOperationException("down"));
            public void EnsureCreated() { }
            public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey) => Array.Empty<AuditEntry>();
            public Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AuditEntry>>(Array.Empty<AuditEntry>());
            public IReadOnlyList<AuditEntry> GetTableHistory(string tableName, int top = 100) => Array.Empty<AuditEntry>();
            public Task<IReadOnlyList<AuditEntry>> GetTableHistoryAsync(string tableName, int top = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AuditEntry>>(Array.Empty<AuditEntry>());
            public Task<PagedAuditResult<AuditEntry>> QueryAsync(AuditQueryFilter filter, CancellationToken cancellationToken = default) => Task.FromResult(new PagedAuditResult<AuditEntry>(Array.Empty<AuditEntry>(), 0, 1, 10));
        }

        [Fact]
        public void AuditTypeMetadata_MostDerivedAuditIgnore_ShadowsBaseProperty()
        {
            var meta = AuditTypeMetadata.Get<ShadowDerivedIgnore>();

            Assert.Null(meta.GetProperty(nameof(ShadowBase.Secret)));
            Assert.NotNull(meta.GetProperty(nameof(ShadowBase.Visible)));
        }

        [Fact]
        public async Task BufferedAuditStore_DisposeAsync_RespectsDisposeTimeout_WhenInnerHangs()
        {
            var reported = new List<Exception>();
            var options = new BufferedAuditStoreOptions
            {
                BatchSize = 1,
                FlushInterval = TimeSpan.FromMilliseconds(20),
                DisposeTimeout = TimeSpan.FromMilliseconds(150),
                OnFlushError = (ex, _) => reported.Add(ex)
            };

            var store = new BufferedAuditStore(new HangingStore(TimeSpan.FromSeconds(30)), options);
            store.Save(Entries.Make(pk: "1"));

            var sw = Stopwatch.StartNew();
            await store.DisposeAsync();
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"DisposeAsync hung for {sw.Elapsed}");
            Assert.NotEmpty(reported);
        }

        [Fact]
        public async Task BufferedAuditStore_DisposeAsync_ReportsRemainingBatches_WhenDrainFails()
        {
            var reportedCounts = new List<int>();
            var options = new BufferedAuditStoreOptions
            {
                BatchSize = 2,
                FlushInterval = TimeSpan.FromSeconds(30),
                DisposeTimeout = TimeSpan.FromSeconds(5),
                OnFlushError = (_, batch) => reportedCounts.Add(batch.Count)
            };

            var store = new BufferedAuditStore(new AlwaysFailStore(), options);
            store.SaveBatch(new[] { Entries.Make(pk: "1"), Entries.Make(pk: "2"), Entries.Make(pk: "3") });

            await store.DisposeAsync();

            Assert.Contains(3, reportedCounts);
        }
    }
}
