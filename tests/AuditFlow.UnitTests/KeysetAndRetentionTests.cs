using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    public class KeysetAndRetentionTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        private static InMemoryAuditStore Seed(int count, bool sameTimestamp = false)
        {
            var store = new InMemoryAuditStore();
            for (int i = 0; i < count; i++)
            {
                store.Save(Entries.Make(pk: i.ToString(), timestampUtc: sameTimestamp ? T0 : T0.AddMinutes(i)));
            }
            return store;
        }

        [Fact]
        public async Task Keyset_WalksAllPages_WithoutGapsOrDuplicates()
        {
            var store = Seed(7);

            var first = await store.QueryAsync(new AuditQueryFilter { PageSize = 3 });
            Assert.Equal(7, first.TotalCount);
            var seen = first.Items.Select(e => e.Id).ToList();
            var last = first.Items.Last();

            var second = await store.QueryAsync(new AuditQueryFilter { PageSize = 3, AfterTimestampUtc = last.TimestampUtc, AfterId = last.Id });
            Assert.Equal(3, second.Items.Count);
            Assert.True(second.HasMore);
            seen.AddRange(second.Items.Select(e => e.Id));
            last = second.Items.Last();

            var third = await store.QueryAsync(new AuditQueryFilter { PageSize = 3, AfterTimestampUtc = last.TimestampUtc, AfterId = last.Id });
            Assert.Single(third.Items);
            Assert.False(third.HasMore);
            seen.AddRange(third.Items.Select(e => e.Id));

            Assert.Equal(7, seen.Distinct().Count());
            Assert.Equal(store.Entries.OrderByDescending(e => e.TimestampUtc).ThenByDescending(e => e.Id).Select(e => e.Id), seen);
        }

        [Fact]
        public async Task Keyset_BreaksTimestampTies_ById()
        {
            var store = Seed(5, sameTimestamp: true);

            var page = await store.QueryAsync(new AuditQueryFilter { PageSize = 2, AfterTimestampUtc = T0, AfterId = 4 });

            Assert.Equal(new long[] { 3, 2 }, page.Items.Select(e => e.Id));
            Assert.True(page.HasMore);
        }

        [Fact]
        public async Task Keyset_RequiresBothCursorFields()
        {
            var store = Seed(1);
            await Assert.ThrowsAsync<ArgumentException>(() => store.QueryAsync(new AuditQueryFilter { AfterId = 1 }));
            await Assert.ThrowsAsync<ArgumentException>(() => store.QueryAsync(new AuditQueryFilter { AfterTimestampUtc = T0 }));
            Assert.False(new AuditQueryFilter { AfterId = 1 }.IsKeyset);
            Assert.True(new AuditQueryFilter { AfterId = 1, AfterTimestampUtc = T0 }.IsKeyset);
        }

        [Fact]
        public void PagedResult_ExplicitHasMore_OverridesTotalDerivation()
        {
            var items = new[] { 1, 2 };
            Assert.True(new PagedAuditResult<int>(items, 2, 1, 2, hasMore: true).HasMore);
            Assert.False(new PagedAuditResult<int>(items, 100, 1, 2, hasMore: false).HasMore);
            Assert.True(new PagedAuditResult<int>(items, 100, 1, 2).HasMore);
        }

        [Fact]
        public async Task InMemoryPrune_DeletesOnlyOlderEntries_InChunks()
        {
            var store = Seed(10);
            IAuditRetentionStore retention = store;

            var deleted = await retention.PruneOlderThanAsync(T0.AddMinutes(7), batchSize: 3);

            Assert.Equal(7, deleted);
            Assert.Equal(3, store.Count);
            Assert.All(store.Entries, e => Assert.True(e.TimestampUtc >= T0.AddMinutes(7)));
            Assert.Equal(0, await retention.PruneOlderThanAsync(T0.AddMinutes(7), 3));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => retention.PruneOlderThanAsync(T0, 0));
        }

        [Fact]
        public async Task InMemoryPrune_HonorsCancellation()
        {
            var store = Seed(3);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => store.PruneOlderThanAsync(T0.AddDays(1), 1, cts.Token));
            Assert.Equal(3, store.Count);
        }
    }
}
