using System;
using System.Linq;
using System.Threading.Tasks;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    public class InMemoryAuditStoreTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static InMemoryAuditStore Seed()
        {
            var store = new InMemoryAuditStore();
            for (int i = 0; i < 12; i++)
            {
                store.Save(Entries.Make(
                    table: i % 3 == 0 ? "Assets" : "Profiles",
                    pk: (i % 4).ToString(),
                    action: (AuditAction)(i % 3 + 1),
                    timestampUtc: T0.AddHours(i),
                    tenant: i % 2 == 0 ? "t-even" : "t-odd",
                    actor: i < 6 ? "alice" : "bob",
                    correlation: i == 5 || i == 6 ? "batch-1" : null));
            }
            return store;
        }

        [Fact]
        public void Save_AssignsSequentialIds()
        {
            var store = new InMemoryAuditStore();
            var a = Entries.Make();
            var b = Entries.Make();
            store.SaveBatch(new[] { a, null!, b });

            Assert.Equal(1, a.Id);
            Assert.Equal(2, b.Id);
            Assert.Equal(2, store.Count);
            store.Clear();
            Assert.Equal(0, store.Count);
        }

        [Fact]
        public async Task TransactionalOverloads_SaveWithoutTouchingConnection()
        {
            var db = new FakeDatabase();
            var conn = db.CreateConnection();
            var store = new InMemoryAuditStore();

            store.Save(conn, null, Entries.Make());
            await store.SaveAsync(conn, null, Entries.Make());
            store.SaveBatch(conn, null, new[] { Entries.Make() });
            await store.SaveBatchAsync(conn, null, new[] { Entries.Make(), Entries.Make() });

            Assert.Equal(5, store.Count);
            Assert.Equal(0, conn.OpenCount);
            Assert.False(conn.IsDisposed);
        }

        [Fact]
        public void History_IsNewestFirst_AndScopedToRecord()
        {
            var store = Seed();

            var history = store.GetHistory("profiles", "1");

            Assert.NotEmpty(history);
            Assert.All(history, e => Assert.Equal("1", e.PrimaryKey));
            Assert.Equal(history.OrderByDescending(e => e.TimestampUtc).Select(e => e.Id), history.Select(e => e.Id));
            Assert.Equal(3, store.GetTableHistory("Profiles", 3).Count);
            Assert.Empty(store.GetTableHistory("Profiles", 0));
        }

        [Theory]
        [InlineData("tenant", 6)]
        [InlineData("table", 4)]
        [InlineData("pk", 3)]
        [InlineData("actor", 6)]
        [InlineData("action", 4)]
        [InlineData("correlation", 2)]
        [InlineData("range", 3)]
        [InlineData("combined", 2)]
        public async Task Query_FiltersByEachCriterion(string criterion, int expected)
        {
            var store = Seed();
            var filter = new AuditQueryFilter { PageSize = 100 };
            switch (criterion)
            {
                case "tenant": filter.TenantId = "t-even"; break;
                case "table": filter.TableName = "Assets"; break;
                case "pk": filter.PrimaryKey = "2"; break;
                case "actor": filter.ActorId = "bob"; break;
                case "action": filter.Action = AuditAction.Delete; break;
                case "correlation": filter.CorrelationId = "batch-1"; break;
                case "range": filter.FromUtc = T0.AddHours(2); filter.ToUtc = T0.AddHours(5); break;
                case "combined": filter.TenantId = "t-odd"; filter.ActorId = "alice"; filter.TableName = "Profiles"; break;
            }

            var result = await store.QueryAsync(filter);

            Assert.Equal(expected, result.TotalCount);
            Assert.Equal(expected, result.Items.Count);
            Assert.All(result.Items, e => Assert.True(filter.Matches(e)));
        }

        [Fact]
        public async Task Query_Paging_ReportsTotals()
        {
            var store = Seed();

            var first = await store.QueryAsync(new AuditQueryFilter { Page = 1, PageSize = 5 });
            var last = await store.QueryAsync(new AuditQueryFilter { Page = 3, PageSize = 5 });
            var beyond = await store.QueryAsync(new AuditQueryFilter { Page = 9, PageSize = 5 });

            Assert.Equal(12, first.TotalCount);
            Assert.Equal(3, first.TotalPages);
            Assert.Equal(5, first.Items.Count);
            Assert.True(first.HasMore);
            Assert.Equal(T0.AddHours(11), first.Items[0].TimestampUtc);

            Assert.Equal(2, last.Items.Count);
            Assert.False(last.HasMore);

            Assert.Empty(beyond.Items);
            Assert.Equal(12, beyond.TotalCount);
        }

        [Fact]
        public void Filter_ClampsPagingValues()
        {
            var filter = new AuditQueryFilter { Page = 0, PageSize = 100_000 };
            Assert.Equal(1, filter.Page);
            Assert.Equal(AuditQueryFilter.MaxPageSize, filter.PageSize);
            filter.PageSize = 0;
            Assert.Equal(1, filter.PageSize);
            filter.Page = 3;
            filter.PageSize = 20;
            Assert.Equal(40, filter.Skip);

            var empty = new PagedAuditResult<AuditEntry>(Array.Empty<AuditEntry>(), 0, 1, 20);
            Assert.Equal(0, empty.TotalPages);
            Assert.False(empty.HasMore);
        }
    }
}
