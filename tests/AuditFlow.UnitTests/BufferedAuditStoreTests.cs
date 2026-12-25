using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    public class BufferedAuditStoreTests
    {
        private static BufferedAuditStoreOptions Quiet(int batchSize = 100, int capacity = 10_000) => new BufferedAuditStoreOptions
        {
            BatchSize = batchSize,
            MaxQueueCapacity = capacity,
            FlushInterval = TimeSpan.FromHours(1)
        };

        [Fact]
        public async Task FlushAsync_WritesQueuedEntries_InBoundedBatches()
        {
            var inner = new RecordingStore();
            using var store = new BufferedAuditStore(inner, Quiet(batchSize: 3));

            for (int i = 0; i < 7; i++) await store.SaveAsync(Entries.Make(pk: i.ToString()));
            await store.FlushAsync();

            Assert.Equal(7, inner.Inner.Count);
            Assert.All(inner.BatchSizes, size => Assert.InRange(size, 1, 3));
            Assert.Equal(7, inner.BatchSizes.Sum());
            Assert.Equal(0, store.PendingCount);
            Assert.All(inner.Inner.Entries, e => Assert.True(e.Id > 0));
        }

        [Fact]
        public async Task Saves_AreDeferred_UntilFlush()
        {
            var inner = new RecordingStore();
            using var store = new BufferedAuditStore(inner, Quiet());

            store.Save(Entries.Make());
            store.SaveBatch(new[] { Entries.Make(), Entries.Make() });

            Assert.Equal(0, inner.Inner.Count);
            Assert.Equal(3, store.PendingCount);
            await store.FlushAsync();
            Assert.Equal(3, inner.Inner.Count);
            Assert.Single(store.GetTableHistory("Profiles", 1));
        }

        [Fact]
        public void Dispose_DrainsPendingEntries_AndRejectsNewWrites()
        {
            var inner = new RecordingStore();
            var store = new BufferedAuditStore(inner, Quiet());
            for (int i = 0; i < 5; i++) store.Save(Entries.Make());

            store.Dispose();
            store.Dispose(); // idempotent

            Assert.Equal(5, inner.Inner.Count);
            Assert.Throws<ObjectDisposedException>(() => store.Save(Entries.Make()));
        }

        [Fact]
        public async Task DisposeAsync_DrainsPendingEntries()
        {
            var inner = new RecordingStore();
            var store = new BufferedAuditStore(inner, Quiet(batchSize: 2));
            await store.SaveBatchAsync(Enumerable.Range(0, 5).Select(i => Entries.Make(pk: i.ToString())));

            await store.DisposeAsync();

            Assert.Equal(5, inner.Inner.Count);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => store.SaveAsync(Entries.Make()));
        }

        [Fact]
        public async Task DropNewest_DiscardsWhenFull_WithoutBlocking()
        {
            var inner = new RecordingStore();
            var options = Quiet(capacity: 2);
            options.OverflowMode = BufferedAuditOverflowMode.DropNewest;
            using var store = new BufferedAuditStore(inner, options);

            store.Save(Entries.Make(pk: "1"));
            store.Save(Entries.Make(pk: "2"));
            store.Save(Entries.Make(pk: "3"));
            await store.SaveAsync(Entries.Make(pk: "4"));

            Assert.Equal(2, store.DroppedCount);
            Assert.Equal(2, store.PendingCount);
            await store.FlushAsync();
            Assert.Equal(new[] { "1", "2" }, inner.Inner.Entries.Select(e => e.PrimaryKey));
        }

        [Fact]
        public void ThrowMode_RejectsWhenFull()
        {
            var options = Quiet(capacity: 1);
            options.OverflowMode = BufferedAuditOverflowMode.Throw;
            using var store = new BufferedAuditStore(new RecordingStore(), options);

            store.Save(Entries.Make());
            Assert.Throws<InvalidOperationException>(() => store.Save(Entries.Make()));
        }

        [Fact]
        public async Task WaitMode_AppliesBackpressure_ThenCompletesAfterBackgroundFlush()
        {
            var inner = new RecordingStore();
            using var store = new BufferedAuditStore(inner, Quiet(capacity: 1));

            await store.SaveAsync(Entries.Make(pk: "1"));
            var blocked = store.SaveAsync(Entries.Make(pk: "2"));

            var finished = await Task.WhenAny(blocked, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(blocked, finished);
            await blocked;
            await store.FlushAsync();

            Assert.Equal(2, inner.Inner.Count);
        }

        [Fact]
        public async Task FailedFlush_IsReportedAndRetained_ThenRetried()
        {
            var inner = new RecordingStore { FailuresRemaining = 1 };
            var reported = new List<int>();
            var options = Quiet();
            options.OnFlushError = (ex, batch) => reported.Add(batch.Count);
            using var store = new BufferedAuditStore(inner, options);

            store.SaveBatch(new[] { Entries.Make(), Entries.Make() });

            await Assert.ThrowsAsync<InvalidOperationException>(() => store.FlushAsync());
            Assert.Equal(new[] { 2 }, reported);
            Assert.Equal(2, store.PendingCount);

            await store.FlushAsync();
            Assert.Equal(2, inner.Inner.Count);
            Assert.Equal(0, store.PendingCount);
        }
    }
}
