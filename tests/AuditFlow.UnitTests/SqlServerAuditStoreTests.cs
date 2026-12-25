using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using AuditFlow.SqlServer;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    public class SqlServerAuditStoreTests
    {
        private static readonly string[] ForbiddenSyntax =
        {
            "CREATE OR ALTER", "TRIM(", "STRING_AGG", "OPENJSON", "DROP TABLE IF EXISTS", "DROP INDEX IF EXISTS", "JSON_VALUE", "JSON_QUERY"
        };

        private static readonly string[] HeaderColumns =
        {
            "Id", "TableName", "EntityType", "PrimaryKey", "Action", "ActorId", "ActorName",
            "TenantId", "CorrelationId", "AuditReason", "MetadataJson", "TimestampUtc", "ChangesJson"
        };

        private static readonly DateTime T0 = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc);

        private static (SqlServerAuditStore Store, FakeDatabase Db) Create(AuditStorageMode mode = AuditStorageMode.NormalizedTables, AuditOptions? options = null)
        {
            var db = new FakeDatabase();
            options ??= new AuditOptions();
            options.StorageMode = mode;
            var store = new SqlServerAuditStore(() => (System.Data.Common.DbConnection)db.CreateConnection(), options);
            return (store, db);
        }

        private static AuditEntry NewEntry(string pk = "1", int changes = 2) => new AuditEntry
        {
            TableName = "Profiles",
            EntityType = "Sample.Profile",
            PrimaryKey = pk,
            Action = AuditAction.Update,
            ActorId = "u1",
            ActorName = "Alice",
            TenantId = "t1",
            CorrelationId = "c1",
            AuditReason = "reason",
            MetadataJson = "{\"host\":\"h1\"}",
            TimestampUtc = T0,
            Changes = Enumerable.Range(0, changes).Select(i => new FieldChange("F" + i, "o" + i, "n" + i, i == 1)).ToList()
        };

        /// <summary>Header table with 5 rows (ids 1..5) and all columns populated.</summary>
        private static DataTable HeaderTable(int rows, bool withJson, int? totalCount = null)
        {
            var table = new DataTable();
            table.Columns.Add("Id", typeof(long));
            table.Columns.Add("TableName", typeof(string));
            table.Columns.Add("EntityType", typeof(string));
            table.Columns.Add("PrimaryKey", typeof(string));
            table.Columns.Add("Action", typeof(int));
            table.Columns.Add("ActorId", typeof(string));
            table.Columns.Add("ActorName", typeof(string));
            table.Columns.Add("TenantId", typeof(string));
            table.Columns.Add("CorrelationId", typeof(string));
            table.Columns.Add("AuditReason", typeof(string));
            table.Columns.Add("MetadataJson", typeof(string));
            table.Columns.Add("TimestampUtc", typeof(DateTime));
            table.Columns.Add("ChangesJson", typeof(string));
            if (totalCount.HasValue) table.Columns.Add("TotalCount", typeof(int));

            for (int i = 1; i <= rows; i++)
            {
                var json = withJson
                    ? AuditEntry.BuildChangesJson(new[] { new FieldChange("Json" + i, "old \"" + i + "\"", "new\n" + i), new FieldChange("Secret", "***", "***", true) })
                    : (object)DBNull.Value;
                var values = new List<object>
                {
                    (long)i, "Profiles", "Sample.Profile", "pk-" + i, (int)AuditAction.Update, "actor-" + i, "Actor " + i,
                    "tenant-" + i, "corr-" + i, "reason-" + i, "{\"n\":" + i + "}", T0.AddMinutes(-i), json
                };
                if (totalCount.HasValue) values.Add(totalCount.Value);
                table.Rows.Add(values.ToArray());
            }
            return table;
        }

        private static DataTable DetailTable(int headers, int perHeader)
        {
            var table = new DataTable();
            table.Columns.Add("AuditLogId", typeof(long));
            table.Columns.Add("FieldName", typeof(string));
            table.Columns.Add("OldValue", typeof(string));
            table.Columns.Add("NewValue", typeof(string));
            table.Columns.Add("IsMasked", typeof(bool));
            for (int h = 1; h <= headers; h++)
            {
                for (int d = 0; d < perHeader; d++)
                {
                    table.Rows.Add((long)h, "Detail" + d, d == 0 ? DBNull.Value : (object)("o" + d), "n" + d, d == 2);
                }
            }
            return table;
        }

        private static void ScriptReads(FakeDatabase db, int rows, bool withJson, int? totalCount = null)
        {
            db.ReaderHandler = cmd => cmd.CommandText.Contains("AuditLogDetail")
                ? DetailTable(rows, 3)
                : HeaderTable(rows, withJson, cmd.CommandText.Contains("TotalCount") ? totalCount ?? rows : (int?)null);
        }

        // ─── Transactional writes ─────────────────────────────────

        [Fact]
        public void SaveBatch_WithCallerTransaction_ReusesIt_AndNeverDisposesOrCommits()
        {
            var (store, db) = Create();
            var conn = db.CreateConnection();
            conn.Open();
            var tx = (FakeTransaction)conn.BeginTransaction();
            db.CreatedConnections.Clear();

            var entries = new[] { NewEntry("1"), NewEntry("2") };
            store.SaveBatch(conn, tx, entries);

            Assert.Equal(2, db.Commands.Count); // 1 set-based header MERGE + 1 multi-row detail insert
            Assert.All(db.Commands, c => Assert.Same(tx, c.Transaction));
            Assert.All(db.Commands, c => Assert.Same(conn, c.Connection));
            Assert.Empty(db.CreatedConnections);
            Assert.Equal(ConnectionState.Open, conn.State);
            Assert.False(conn.IsDisposed);
            Assert.False(tx.Committed);
            Assert.False(tx.RolledBack);
            Assert.False(tx.IsDisposed);
            Assert.All(entries, e => Assert.True(e.Id >= 1000));
            var detail = db.Commands.Single(c => c.Kind == "nonquery");
            Assert.Equal(entries[0].Id, (long)detail.Parameters["AuditLogId0"]!);
            Assert.Equal(entries[1].Id, (long)detail.Parameters["AuditLogId3"]!);
        }

        [Fact]
        public async Task SaveBatchAsync_WithCallerTransaction_ReusesIt_AndNeverDisposesOrCommits()
        {
            var (store, db) = Create();
            var conn = db.CreateConnection();
            await conn.OpenAsync();
            var tx = (FakeTransaction)await conn.BeginTransactionAsync();

            await store.SaveAsync(conn, tx, NewEntry());

            Assert.Equal(3, db.Commands.Count);
            Assert.All(db.Commands, c => Assert.Same(tx, c.Transaction));
            Assert.Equal(ConnectionState.Open, conn.State);
            Assert.False(conn.IsDisposed);
            Assert.False(tx.Committed);
            Assert.False(tx.IsDisposed);
        }

        [Fact]
        public void Save_WithClosedCallerConnection_OpensAndClosesIt_WithoutDisposing()
        {
            var (store, db) = Create();
            var conn = db.CreateConnection();

            store.Save(conn, null, NewEntry());

            Assert.Equal(1, conn.OpenCount);
            Assert.Equal(ConnectionState.Closed, conn.State);
            Assert.False(conn.IsDisposed);
            Assert.All(db.Commands, c => Assert.Null(c.Transaction));
        }

        [Fact]
        public async Task StoreOwnedBatch_CommitsOwnTransaction_AndDisposesOwnConnection()
        {
            var (store, db) = Create();

            await store.SaveBatchAsync(new[] { NewEntry("1"), NewEntry("2") });
            store.SaveBatch(new[] { NewEntry("3") });

            Assert.Equal(2, db.CreatedConnections.Count);
            Assert.All(db.CreatedConnections, c =>
            {
                Assert.True(c.IsDisposed);
                var tx = Assert.Single(c.Transactions);
                Assert.True(tx.Committed);
                Assert.True(tx.IsDisposed);
            });
            Assert.All(db.Commands, c => Assert.NotNull(c.Transaction));
        }

        [Fact]
        public void Write_HeaderParameters_CoverAllColumns_PerStorageMode()
        {
            var (normalized, db1) = Create(AuditStorageMode.NormalizedTables);
            normalized.Save(NewEntry());
            var header = db1.Commands.First(c => c.Kind == "scalar");
            Assert.Null(header.Parameters["ChangesJson"]);
            Assert.Equal("t1", header.Parameters["TenantId"]);
            Assert.Equal("c1", header.Parameters["CorrelationId"]);
            Assert.Equal("reason", header.Parameters["AuditReason"]);
            Assert.Equal("{\"host\":\"h1\"}", header.Parameters["MetadataJson"]);
            Assert.Equal(2, header.Parameters["Action"]);
            Assert.Equal(2, db1.Commands.Count(c => c.Kind == "nonquery"));

            var (json, db2) = Create(AuditStorageMode.SingleTableJson);
            var entry = NewEntry();
            json.Save(entry);
            Assert.Equal(entry.BuildChangesJson(), db2.Commands.Single().Parameters["ChangesJson"]);
            Assert.DoesNotContain(db2.Commands, c => c.Text.Contains("AuditLogDetail"));

            var (both, db3) = Create(AuditStorageMode.Both);
            both.Save(NewEntry());
            Assert.NotNull(db3.Commands.First().Parameters["ChangesJson"]);
            Assert.Equal(2, db3.Commands.Count(c => c.Text.Contains("AuditLogDetail")));
        }

        // ─── Reads: no N+1 ────────────────────────────────────────

        [Fact]
        public void GetHistory_FiveEntriesWithDetails_UsesTwoQueries_AndHydratesAllColumns()
        {
            var (store, db) = Create();
            ScriptReads(db, rows: 5, withJson: false);

            var history = store.GetHistory("Profiles", "pk-1");

            Assert.Equal(2, db.Commands.Count);
            var headerSql = db.Commands[0].Text;
            Assert.All(HeaderColumns, col => Assert.Contains(col, headerSql));
            var detail = db.Commands[1];
            Assert.Contains("AuditLogId IN", detail.Text);
            Assert.Equal(5, detail.Parameters.Count);

            Assert.Equal(5, history.Count);
            var first = history[0];
            Assert.Equal(1, first.Id);
            Assert.Equal("tenant-1", first.TenantId);
            Assert.Equal("corr-1", first.CorrelationId);
            Assert.Equal("reason-1", first.AuditReason);
            Assert.Equal("{\"n\":1}", first.MetadataJson);
            Assert.Equal("actor-1", first.ActorId);
            Assert.Equal("Actor 1", first.ActorName);
            Assert.Equal("Sample.Profile", first.EntityType);
            Assert.Equal(DateTimeKind.Utc, first.TimestampUtc.Kind);
            Assert.All(history, e => Assert.Equal(3, e.Changes.Count));
            Assert.Null(first.Changes[0].OldValue);
            Assert.True(first.Changes[2].IsMasked);
            Assert.Single(db.CreatedConnections, c => c.IsDisposed);
        }

        [Fact]
        public async Task GetHistoryAsync_And_GetTableHistory_UseAtMostTwoQueries()
        {
            var (store, db) = Create();
            ScriptReads(db, rows: 5, withJson: false);

            var async = await store.GetHistoryAsync("Profiles", "pk-1");
            Assert.Equal(2, db.Commands.Count);
            Assert.Equal(5, async.Count);

            db.Commands.Clear();
            var table = store.GetTableHistory("Profiles", 5);
            Assert.Equal(2, db.Commands.Count);
            Assert.Contains("TOP (@Top)", db.Commands[0].Text);
            Assert.Equal(5, db.Commands[0].Parameters["Top"]);
            Assert.All(table, e => Assert.Equal(3, e.Changes.Count));

            db.Commands.Clear();
            var tableAsync = await store.GetTableHistoryAsync("Profiles", 5);
            Assert.Equal(2, db.Commands.Count);
            Assert.Equal(5, tableAsync.Count);
            Assert.Empty(store.GetTableHistory("Profiles", 0));
        }

        [Fact]
        public async Task QueryAsync_FiveEntriesWithDetails_UsesTwoQueries_AndWindowTotal()
        {
            var (store, db) = Create();
            ScriptReads(db, rows: 5, withJson: false, totalCount: 42);

            var result = await store.QueryAsync(new AuditQueryFilter
            {
                TenantId = "tenant-1",
                TableName = "Profiles",
                PrimaryKey = "pk-1",
                ActorId = "actor-1",
                CorrelationId = "corr-1",
                Action = AuditAction.Update,
                FromUtc = T0.AddDays(-1),
                ToUtc = T0.AddDays(1),
                Page = 2,
                PageSize = 5
            });

            Assert.Equal(2, db.Commands.Count);
            var page = db.Commands[0];
            Assert.Contains("COUNT(*) OVER()", page.Text);
            Assert.Contains("OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", page.Text);
            foreach (var col in new[] { "TenantId", "TableName", "PrimaryKey", "ActorId", "CorrelationId", "Action", "FromUtc", "ToUtc" })
                Assert.Contains("@" + col, page.Text);
            Assert.Equal(5, page.Parameters["Skip"]);
            Assert.Equal(5, page.Parameters["Take"]);

            Assert.Equal(42, result.TotalCount);
            Assert.Equal(9, result.TotalPages);
            Assert.True(result.HasMore);
            Assert.Equal(5, result.Items.Count);
            Assert.All(result.Items, e => Assert.Equal(3, e.Changes.Count));
        }

        [Fact]
        public async Task QueryAsync_PageBeyondEnd_FallsBackToCount_WithoutDetailQuery()
        {
            var (store, db) = Create();
            db.ReaderHandler = _ => HeaderTable(0, withJson: false, totalCount: 0);
            db.ScalarHandler = _ => 12;

            var result = await store.QueryAsync(new AuditQueryFilter { Page = 10, PageSize = 5 });

            Assert.Equal(2, db.Commands.Count);
            Assert.Equal("scalar", db.Commands[1].Kind);
            Assert.StartsWith("SELECT COUNT(*) FROM", db.Commands[1].Text);
            Assert.Equal(12, result.TotalCount);
            Assert.Empty(result.Items);

            db.Commands.Clear();
            var empty = await store.QueryAsync(new AuditQueryFilter());
            Assert.Single(db.Commands);
            Assert.Equal(0, empty.TotalCount);
        }

        // ─── SingleTableJson ──────────────────────────────────────

        [Fact]
        public async Task SingleTableJson_ParsesChangesJson_WithoutDetailQuery()
        {
            var (store, db) = Create(AuditStorageMode.SingleTableJson);
            ScriptReads(db, rows: 5, withJson: true);

            var history = store.GetHistory("Profiles", "pk-1");
            var query = await store.QueryAsync(new AuditQueryFilter { PageSize = 5 });

            Assert.Equal(2, db.Commands.Count); // one header query per call
            Assert.DoesNotContain(db.Commands, c => c.Text.Contains("AuditLogDetail"));
            Assert.DoesNotContain(db.Commands, c => c.Text.IndexOf("OPENJSON", StringComparison.OrdinalIgnoreCase) >= 0);

            var changes = history[2].Changes;
            Assert.Equal(2, changes.Count);
            Assert.Equal("Json3", changes[0].FieldName);
            Assert.Equal("old \"3\"", changes[0].OldValue);
            Assert.Equal("new\n3", changes[0].NewValue);
            Assert.True(changes[1].IsMasked);
            Assert.Equal(5, query.TotalCount);
            Assert.All(query.Items, e => Assert.Equal(2, e.Changes.Count));
        }

        [Fact]
        public void BothMode_DetailRowsTakePrecedenceOverJson()
        {
            var (store, db) = Create(AuditStorageMode.Both);
            ScriptReads(db, rows: 5, withJson: true);

            var history = store.GetHistory("Profiles", "pk-1");

            Assert.Equal(2, db.Commands.Count);
            Assert.All(history, e => Assert.Equal("Detail0", e.Changes[0].FieldName));
        }

        // ─── SQL Server 2012 compatibility ────────────────────────

        [Fact]
        public async Task AllGeneratedSql_ContainsNoSqlServer2016PlusSyntax()
        {
            var (store, db) = Create(AuditStorageMode.Both, new AuditOptions { SchemaName = "audit", TablePrefix = "x_" });
            ScriptReads(db, rows: 5, withJson: true);

            store.EnsureCreated();
            await store.EnsureCreatedAsync();
            store.Save(NewEntry());
            await store.SaveBatchAsync(new[] { NewEntry("2"), NewEntry("3") });
            store.GetHistory("Profiles", "1");
            store.GetTableHistory("Profiles");
            await store.QueryAsync(new AuditQueryFilter { TenantId = "t" });
            db.ReaderHandler = _ => HeaderTable(0, false, 0);
            db.ScalarHandler = _ => 0;
            await store.QueryAsync(new AuditQueryFilter { Page = 3 });

            var allSql = db.Commands.Select(c => c.Text).Concat(store.GetSchemaStatements()).ToList();
            Assert.True(allSql.Count > 20);
            foreach (var sql in allSql)
            {
                foreach (var forbidden in ForbiddenSyntax)
                    Assert.True(sql.IndexOf(forbidden, StringComparison.OrdinalIgnoreCase) < 0, "Forbidden '" + forbidden + "' in: " + sql);
            }
        }

        [Fact]
        public void SchemaStatements_AreIdempotentlyGuarded_AndQuoteIdentifiers()
        {
            var (store, _) = Create(options: new AuditOptions { SchemaName = "audit]x", TablePrefix = "p_" });

            var ddl = store.GetSchemaStatements();

            Assert.StartsWith("IF SCHEMA_ID(N'audit]x') IS NULL EXEC(N'CREATE SCHEMA [audit]]x]');", ddl[0]);
            Assert.All(ddl, s => Assert.StartsWith("IF ", s));
            Assert.Contains(ddl, s => s.Contains("CREATE TABLE [audit]]x].[p_AuditLog]"));
            Assert.Contains(ddl, s => s.Contains("CREATE TABLE [audit]]x].[p_AuditLogDetail]"));
            Assert.Contains(ddl, s => s.Contains("IF COL_LENGTH(") && s.Contains("N'TenantId'"));
            Assert.Contains(ddl, s => s.Contains("ON DELETE CASCADE"));
            Assert.Contains(ddl, s => s.Contains("FROM sys.indexes"));
        }

        [Fact]
        public void EnsureCreated_ExecutesEveryStatement_OnOwnedConnection()
        {
            var (store, db) = Create();

            store.EnsureCreated();

            Assert.Equal(store.GetSchemaStatements().Count, db.Commands.Count);
            Assert.True(Assert.Single(db.CreatedConnections).IsDisposed);
        }

        [Fact]
        public void Constructor_ValidatesArguments()
        {
            Assert.Throws<ArgumentException>(() => new SqlServerAuditStore(" "));
            Assert.Throws<ArgumentNullException>(() => new SqlServerAuditStore((Func<System.Data.Common.DbConnection>)null!));
            Assert.Throws<ArgumentException>(() => new SqlServerAuditStore("Server=.;Database=x", new AuditOptions { SchemaName = "" }));
            Assert.Throws<ArgumentException>(() => new SqlServerAuditStore("Server=.;Database=x", new AuditOptions { AuditTableName = " " }));

            ITransactionalAuditStore store = new SqlServerAuditStore("Server=.;Database=x");
            Assert.IsAssignableFrom<IAuditStore>(store);
        }
    }
}
