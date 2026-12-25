using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    public class CompositeAuditStoreTests
    {
        [Fact]
        public void FanOut_WritesEveryStore_AndKeepsPrimaryIds()
        {
            var primary = new InMemoryAuditStore();
            var secondary = new InMemoryAuditStore();
            secondary.SaveBatch(new[] { Entries.Make(), Entries.Make(), Entries.Make() }); // shift secondary ids
            var composite = new CompositeAuditStore(primary, secondary);

            var a = Entries.Make(pk: "a");
            var b = Entries.Make(pk: "b");
            composite.SaveBatch(new[] { a, b });

            Assert.Equal(2, primary.Count);
            Assert.Equal(5, secondary.Count);
            Assert.Equal(1, a.Id);
            Assert.Equal(2, b.Id);
        }

        [Fact]
        public async Task FanOutAsync_SingleSave_AndReadsFromPrimary()
        {
            var primary = new InMemoryAuditStore();
            var secondary = new InMemoryAuditStore();
            var composite = new CompositeAuditStore(primary, secondary);

            await composite.SaveAsync(Entries.Make(pk: "9"));

            Assert.Equal(1, secondary.Count);
            Assert.Single(await composite.GetHistoryAsync("Profiles", "9"));
            secondary.Save(Entries.Make(pk: "only-secondary"));
            Assert.Empty(composite.GetHistory("Profiles", "only-secondary"));
            Assert.Equal(1, (await composite.QueryAsync(new AuditQueryFilter())).TotalCount);
        }

        [Fact]
        public void StrictMode_StopsAtFirstFailure()
        {
            var first = new InMemoryAuditStore();
            var failing = new ThrowingStore();
            var last = new InMemoryAuditStore();
            var composite = new CompositeAuditStore(first, failing, last);

            Assert.Throws<InvalidOperationException>(() => composite.Save(Entries.Make()));
            Assert.Equal(1, first.Count);
            Assert.Equal(0, last.Count);
            Assert.False(composite.BestEffort);
        }

        [Fact]
        public async Task BestEffort_ContinuesPastFailures_AndReportsThem()
        {
            var first = new InMemoryAuditStore();
            var failing = new ThrowingStore();
            var last = new InMemoryAuditStore();
            var errors = new List<IAuditStore>();
            var composite = new CompositeAuditStore(new IAuditStore[] { first, failing, last }, bestEffort: true, onError: (s, _) => errors.Add(s));

            composite.Save(Entries.Make());
            await composite.SaveBatchAsync(new[] { Entries.Make(), Entries.Make() });

            Assert.Equal(3, first.Count);
            Assert.Equal(3, last.Count);
            Assert.Equal(new IAuditStore[] { failing, failing }, errors);
        }

        [Fact]
        public async Task BestEffort_AllStoresFailing_ThrowsAggregate()
        {
            var composite = new CompositeAuditStore(new IAuditStore[] { new ThrowingStore(), new ThrowingStore() }, bestEffort: true);

            var sync = Assert.Throws<AggregateException>(() => composite.Save(Entries.Make()));
            Assert.Equal(2, sync.InnerExceptions.Count);
            await Assert.ThrowsAsync<AggregateException>(() => composite.SaveAsync(Entries.Make()));
        }

        [Fact]
        public void Constructor_RequiresAtLeastOneStore()
        {
            Assert.Throws<ArgumentException>(() => new CompositeAuditStore(new IAuditStore[] { null! }));
            Assert.Throws<ArgumentNullException>(() => new CompositeAuditStore((IEnumerable<IAuditStore>)null!));
        }
    }
}
