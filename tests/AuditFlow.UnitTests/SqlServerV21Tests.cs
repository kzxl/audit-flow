using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using AuditFlow.SqlServer;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    public class SqlServerV21Tests
    {
        private const int SqlServerParameterLimit = 2100;

        private static readonly string[] ForbiddenSyntax =
        {
            "CREATE OR ALTER", "TRIM(", "STRING_AGG", "OPENJSON", "DROP TABLE IF EXISTS", "DROP INDEX IF EXISTS", "JSON_VALUE", "JSON_QUERY"
        };

        private static readonly DateTime T0 = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc);

        private static (SqlServerAuditStore Store, FakeDatabase Db) Create(
            AuditStorageMode mode = AuditStorageMode.NormalizedTables, bool integrity = false)
        {
            var db = new FakeDatabase();
            var options = new AuditOptions { StorageMode = mode, EnableIntegrityColumns = integrity };
            var store = new SqlServerAuditStore(() => (System.Data.Common.DbConnection)db.CreateConnection(), options);
            return (store, db);
        }

        private static AuditEntry NewEntry(string pk, int changes = 2, string? tenant = "t1") => new AuditEntry
        {
            TableName = "Profiles",
            PrimaryKey = pk,
            Action = AuditAction.Update,
            TenantId = tenant,
            TimestampUtc = T0,
            Changes = Enumerable.Range(0, changes).Select(i => new FieldChange("F" + i, "o" + i, "n" + i, i == 1)).ToList()
        };

        private static List<AuditEntry> Many(int count, int changes = 2) =>
            Enumerable.Range(0, count).Select(i => NewEntry(i.ToString(), changes)).ToList();

        private static DataTable HeaderTable(int rows, bool integrity)
        {
            var table = new DataTable();
            foreach (var name in new[] { "TableName", "EntityType", "PrimaryKey", "ActorId", "ActorName", "TenantId", "CorrelationId", "AuditReason", "MetadataJson", "ChangesJson" })
                table.Columns.Add(name, typeof(string));
            table.Columns.Add("Id", typeof(long));
            table.Columns.Add("Action", typeof(int));
            table.Columns.Add("TimestampUtc", typeof(DateTime));
            if (integrity)
            {
                table.Columns.Add("PrevHash", typeof(string));
                table.Columns.Add("EntryHash", typeof(string));
                table.Columns.Add("HashAlgorithm", typeof(string));
            }

            for (int i = 1; i <= rows; i++)
            {
                var row = table.NewRow();
                row["Id"] = (long)i;
                row["TableName"] = "Profiles";
                row["PrimaryKey"] = "pk-" + i;
                row["Action"] = (int)AuditAction.Update;
                row["TimestampUtc"] = T0.AddMinutes(-i);
                if (integrity)
                {
                    row["PrevHash"] = "prev-" + i;
                    row["EntryHash"] = "hash-" + i;
                    row["HashAlgorithm"] = "SHA256";
                }
                table.Rows.Add(row);
            }
            return table;
        }

        // ─── Set-based batch writes ───────────────────────────────

        [Fact]
        public async Task SaveBatchAsync_UsesMergeOutput_AndCorrelatesIdsByBatchIndex()
        {
            var (store, db) = Create();
            var entries = Many(3);

            await store.SaveBatchAsync(entries);

            var merge = Assert.Single(db.Commands, c => c.Kind == "reader");
            Assert.Contains("DECLARE @Map TABLE (BatchIndex INT NOT NULL PRIMARY KEY, Id BIGINT NOT NULL);", merge.Text);
            Assert.Contains("MERGE INTO [dbo].[AuditLog] AS tgt", merge.Text);
            Assert.Contains("USING (VALUES (0, @TableName0", merge.Text);
            Assert.Contains("ON 1 = 0", merge.Text);
            Assert.Contains("WHEN NOT MATCHED THEN", merge.Text);
            Assert.Contains("OUTPUT src.BatchIndex, INSERTED.Id INTO @Map (BatchIndex, Id);", merge.Text);
            Assert.Equal(new long[] { 1000, 1001, 1002 }, entries.Select(e => e.Id));

            var detail = Assert.Single(db.Commands, c => c.Kind == "nonquery");
            Assert.StartsWith("INSERT INTO [dbo].[AuditLogDetail] (AuditLogId, FieldName, OldValue, NewValue, IsMasked) VALUES (@AuditLogId0", detail.Text);
            Assert.Equal(1000L, detail.Parameters["AuditLogId0"]);
            Assert.Equal(1000L, detail.Parameters["AuditLogId1"]);
            Assert.Equal(1001L, detail.Parameters["AuditLogId2"]);
            Assert.Equal(1002L, detail.Parameters["AuditLogId5"]);
            Assert.Equal("F1", detail.Parameters["FieldName3"]);
            Assert.True((bool)detail.Parameters["IsMasked3"]!);
            Assert.All(db.Commands, c => Assert.NotNull(c.Transaction));
        }

        [Fact]
        public void SaveBatch_IdentityMapInAnyRowOrder_IsAppliedByBatchIndex()
        {
            var (store, db) = Create(AuditStorageMode.SingleTableJson);
            db.IdentityMapTransform = map =>
            {
                var reversed = map.Clone();
                foreach (var row in map.Rows.Cast<DataRow>().Reverse()) reversed.ImportRow(row);
                return reversed;
            };
            var entries = Many(4);

            store.SaveBatch(entries);

            Assert.Equal(new long[] { 1000, 1001, 1002, 1003 }, entries.Select(e => e.Id));
            Assert.Single(db.Commands); // JSON mode: no detail statements
            Assert.Equal(entries[2].BuildChangesJson(), db.Commands[0].Parameters["ChangesJson2"]);
        }

        [Fact]
        public async Task SaveBatch_IdentityMapMismatch_Throws()
        {
            var (store, db) = Create();
            db.IdentityMapTransform = map =>
            {
                map.Rows.RemoveAt(0);
                return map;
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveBatchAsync(Many(2)));
            Assert.Contains("returned 1 identities for 2 rows", ex.Message);
        }

        [Fact]
        public async Task SaveBatch_ChunksHeadersAt120_AndDetailsAt300_StayingUnderParameterLimit()
        {
            var (store, db) = Create(AuditStorageMode.Both, integrity: true);
            var entries = Many(250, changes: 2);

            await store.SaveBatchAsync(entries);

            var merges = db.Commands.Where(c => c.Kind == "reader").ToList();
            Assert.Equal(3, merges.Count);
            Assert.Equal(new[] { 120 * 15, 120 * 15, 10 * 15 }, merges.Select(c => c.Parameters.Count));

            var details = db.Commands.Where(c => c.Kind == "nonquery").ToList();
            Assert.Equal(2, details.Count); // 500 detail rows
            Assert.Equal(new[] { 300 * 5, 200 * 5 }, details.Select(c => c.Parameters.Count));
            Assert.All(db.Commands, c => Assert.True(c.Parameters.Count < SqlServerParameterLimit));

            Assert.Equal(250, entries.Select(e => e.Id).Distinct().Count());
            Assert.Equal(entries[249].Id, details[1].Parameters["AuditLogId199"]);
            Assert.Equal(entries[150].Id, details[1].Parameters["AuditLogId0"]);
        }

        [Fact]
        public void SingleEntry_KeepsScopeIdentityPath()
        {
            var (store, db) = Create();
            store.SaveBatch(new[] { NewEntry("1") });

            Assert.Contains("SCOPE_IDENTITY()", db.Commands[0].Text);
            Assert.DoesNotContain(db.Commands, c => c.Text.Contains("MERGE"));
        }

        [Fact]
        public void CallerTransaction_SetBasedBatch_NeverCommitsOrDisposes()
        {
            var (store, db) = Create();
            var conn = db.CreateConnection();
            conn.Open();
            var tx = (FakeTransaction)conn.BeginTransaction();

            store.SaveBatch(conn, tx, Many(5));

            Assert.All(db.Commands, c => Assert.Same(tx, c.Transaction));
            Assert.False(tx.Committed);
            Assert.False(tx.IsDisposed);
            Assert.False(conn.IsDisposed);
        }

        // ─── Integrity columns ────────────────────────────────────

        [Fact]
        public void IntegrityColumns_AreAdditive_AndOptIn()
        {
            var (plain, _) = Create();
            Assert.DoesNotContain(plain.GetSchemaStatements(), s => s.Contains("EntryHash"));

            var (store, db) = Create(integrity: true);
            var ddl = store.GetSchemaStatements();
            Assert.Contains(ddl, s => s.Contains("IF COL_LENGTH(N'[dbo].[AuditLog]', N'PrevHash') IS NULL ALTER TABLE [dbo].[AuditLog] ADD [PrevHash] NVARCHAR(128) NULL;"));
            Assert.Contains(ddl, s => s.Contains("ADD [EntryHash] NVARCHAR(128) NULL;"));
            Assert.Contains(ddl, s => s.Contains("ADD [HashAlgorithm] NVARCHAR(64) NULL;"));
            Assert.Contains(ddl, s => s.Contains("IX_AuditLog_Tenant_Id"));

            var entry = NewEntry("1");
            AuditIntegrity.Seal(entry, "prev", Sha256AuditIntegritySigner.Instance);
            store.Save(entry);
            var insert = db.Commands.First(c => c.Kind == "scalar");
            Assert.Contains("PrevHash, EntryHash, HashAlgorithm", insert.Text);
            Assert.Equal("prev", insert.Parameters["PrevHash"]);
            Assert.Equal(entry.EntryHash, insert.Parameters["EntryHash"]);
            Assert.Equal("SHA256", insert.Parameters["HashAlgorithm"]);
        }

        [Fact]
        public void IntegrityColumns_AreReadBack()
        {
            var (store, db) = Create(AuditStorageMode.SingleTableJson, integrity: true);
            db.ReaderHandler = _ => HeaderTable(2, integrity: true);

            var history = store.GetHistory("Profiles", "pk-1");

            Assert.Contains("PrevHash, EntryHash, HashAlgorithm", db.Commands[0].Text);
            Assert.Equal("prev-1", history[0].PrevHash);
            Assert.Equal("hash-1", history[0].EntryHash);
            Assert.Equal("SHA256", history[0].HashAlgorithm);
        }

        // ─── Keyset paging ────────────────────────────────────────

        [Fact]
        public async Task QueryAsync_Keyset_FetchesTakePlusOne_WithoutWindowCount()
        {
            var (store, db) = Create(AuditStorageMode.SingleTableJson);
            db.ReaderHandler = _ => HeaderTable(4, integrity: false);

            var result = await store.QueryAsync(new AuditQueryFilter
            {
                TenantId = "t1",
                PageSize = 3,
                AfterTimestampUtc = T0,
                AfterId = 500
            });

            var sql = Assert.Single(db.Commands).Text;
            Assert.StartsWith("SELECT TOP (@Take) ", sql);
            Assert.DoesNotContain("COUNT(*) OVER()", sql);
            Assert.DoesNotContain("OFFSET", sql);
            Assert.Contains("(TimestampUtc < @AfterTimestampUtc OR (TimestampUtc = @AfterTimestampUtc AND Id < @AfterId))", sql);
            Assert.Contains("TenantId = @TenantId", sql);
            Assert.EndsWith("ORDER BY TimestampUtc DESC, Id DESC;", sql);
            Assert.Equal(4, db.Commands[0].Parameters["Take"]);
            Assert.Equal(500L, db.Commands[0].Parameters["AfterId"]);

            Assert.Equal(3, result.Items.Count);
            Assert.True(result.HasMore);
            Assert.Equal(new long[] { 1, 2, 3 }, result.Items.Select(e => e.Id));
        }

        [Fact]
        public async Task QueryAsync_Keyset_LastPage_HasNoMore_AndLoadsDetailsOnce()
        {
            var (store, db) = Create();
            db.ReaderHandler = cmd => cmd.CommandText.Contains("AuditLogDetail") ? new DataTable() : HeaderTable(2, integrity: false);

            var result = await store.QueryAsync(new AuditQueryFilter { PageSize = 5, AfterTimestampUtc = T0, AfterId = 9 });

            Assert.Equal(2, db.Commands.Count); // headers + one batched detail query
            Assert.False(result.HasMore);
            Assert.Equal(2, result.Items.Count);
        }

        [Fact]
        public async Task QueryAsync_Keyset_RequiresBothFields()
        {
            var (store, db) = Create();
            await Assert.ThrowsAsync<ArgumentException>(() => store.QueryAsync(new AuditQueryFilter { AfterId = 1 }));
            Assert.Empty(db.Commands);
        }

        // ─── Retention ────────────────────────────────────────────

        [Fact]
        public async Task PruneOlderThanAsync_DeletesDetailsBeforeHeaders_InChunkedTransactions()
        {
            var (store, db) = Create();
            var answers = new Queue<int>(new[] { 3, 3, 1 });
            db.ScalarHandler = _ => answers.Dequeue();

            var deleted = await store.PruneOlderThanAsync(T0, batchSize: 3);

            Assert.Equal(7, deleted);
            Assert.Equal(3, db.Commands.Count);
            var sql = db.Commands[0].Text;
            Assert.Contains("SELECT TOP (@BatchSize) Id FROM [dbo].[AuditLog] WHERE TimestampUtc < @CutoffUtc ORDER BY Id;", sql);
            Assert.Contains("DELETE TOP (@BatchSize) d FROM [dbo].[AuditLogDetail] AS d INNER JOIN @Ids AS i ON i.Id = d.AuditLogId;", sql);
            Assert.True(sql.IndexOf("[dbo].[AuditLogDetail]", StringComparison.Ordinal) < sql.IndexOf("DELETE h FROM [dbo].[AuditLog]", StringComparison.Ordinal));
            Assert.Equal(3, db.Commands[0].Parameters["BatchSize"]);
            Assert.Equal(T0, db.Commands[0].Parameters["CutoffUtc"]);

            var conn = Assert.Single(db.CreatedConnections);
            Assert.True(conn.IsDisposed);
            Assert.Equal(3, conn.Transactions.Count);
            Assert.All(conn.Transactions, tx => Assert.True(tx.Committed));
            Assert.Equal(3, db.Commands.Select(c => c.Transaction).Distinct().Count());
        }

        [Fact]
        public async Task PruneOlderThanAsync_JsonMode_SkipsDetailTable_AndValidatesBatchSize()
        {
            var (store, db) = Create(AuditStorageMode.SingleTableJson);
            db.ScalarHandler = _ => 0;

            Assert.Equal(0, await store.PruneOlderThanAsync(T0, 100));
            Assert.DoesNotContain("AuditLogDetail", db.Commands[0].Text);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.PruneOlderThanAsync(T0, 0));
            Assert.IsAssignableFrom<IAuditRetentionStore>(store);
        }

        // ─── Multi-node chaining (sp_getapplock) ──────────────────

        private static void ScriptChain(FakeDatabase db, Func<string?, string?> head, int lockResult = 0)
        {
            long next = 5000;
            db.ScalarHandler = cmd =>
            {
                if (cmd.CommandText.Contains("sp_getapplock")) return lockResult;
                if (cmd.CommandText.Contains("EntryHash IS NOT NULL"))
                {
                    string? tenant = null;
                    foreach (System.Data.Common.DbParameter p in cmd.Parameters)
                    {
                        if (p.ParameterName.TrimStart('@') == "TenantId") tenant = (string?)p.Value;
                    }
                    return head(tenant);
                }
                return next++;
            };
        }

        [Fact]
        public async Task ChainedSqlStore_LocksPerTenant_ReadsHead_SealsAndWrites_InOneTransaction()
        {
            var (inner, db) = Create(integrity: true);
            ScriptChain(db, tenant => tenant == "a" ? "head-a" : null);
            var signer = Sha256AuditIntegritySigner.Instance;
            var store = new SqlServerChainedAuditStore(inner, signer, new SqlServerChainedAuditStoreOptions { LockTimeoutMilliseconds = 1234 });

            var entries = new List<AuditEntry> { NewEntry("1", tenant: "b"), NewEntry("2", tenant: "a"), NewEntry("3", tenant: "b"), NewEntry("4", tenant: null) };
            await store.SaveBatchAsync(entries);

            var locks = db.Commands.Where(c => c.Text.Contains("sp_getapplock")).ToList();
            Assert.Equal(3, locks.Count);
            Assert.All(locks, c =>
            {
                Assert.Contains("@LockMode = N'Exclusive'", c.Text);
                Assert.Contains("@LockOwner = N'Transaction'", c.Text);
                Assert.Equal(1234, c.Parameters["LockTimeout"]);
                Assert.StartsWith("AuditFlow:dbo.AuditLog:", (string)c.Parameters["Resource"]!);
            });
            Assert.Equal(store.GetLockResource(null), locks[0].Parameters["Resource"]);
            Assert.Equal(store.GetLockResource("a"), locks[1].Parameters["Resource"]);
            Assert.Equal(store.GetLockResource("b"), locks[2].Parameters["Resource"]);

            // Each lock is taken before its head read, and all heads are read before the insert.
            var heads = db.Commands.Where(c => c.Text.Contains("EntryHash IS NOT NULL")).ToList();
            Assert.Equal(3, heads.Count);
            Assert.Contains(heads, h => h.Text.Contains("TenantId IS NULL"));
            int lastHeadIndex = db.Commands.IndexOf(heads.Last());
            int insertIndex = db.Commands.FindIndex(c => c.Text.Contains("MERGE INTO"));
            Assert.True(lastHeadIndex < insertIndex);

            var conn = Assert.Single(db.CreatedConnections);
            var tx = Assert.Single(conn.Transactions);
            Assert.True(tx.Committed);
            Assert.All(db.Commands, c => Assert.Same(tx, c.Transaction));

            Assert.Equal("head-a", entries[1].PrevHash);
            Assert.Null(entries[0].PrevHash);
            Assert.Equal(entries[0].EntryHash, entries[2].PrevHash);
            Assert.Null(entries[3].PrevHash);
            Assert.True(AuditChainVerifier.Verify(new[] { entries[0], entries[2] }, signer, null).IsValid);
            Assert.True(AuditChainVerifier.Verify(new[] { entries[1] }, signer, "head-a").IsValid);

            var merge = db.Commands.Single(c => c.Text.Contains("MERGE INTO"));
            Assert.Equal(entries[1].EntryHash, merge.Parameters["EntryHash1"]);
        }

        [Fact]
        public void ChainedSqlStore_CallerOwned_RequiresTransaction_AndNeverCommits()
        {
            var (inner, db) = Create(integrity: true);
            ScriptChain(db, _ => null);
            var store = new SqlServerChainedAuditStore(inner, new HmacAuditIntegritySigner(new byte[32]));
            var conn = db.CreateConnection();
            conn.Open();

            Assert.Throws<ArgumentNullException>(() => store.Save(conn, null, NewEntry("1")));

            var tx = (FakeTransaction)conn.BeginTransaction();
            store.Save(conn, tx, NewEntry("1"));

            Assert.False(tx.Committed);
            Assert.False(tx.IsDisposed);
            Assert.Contains(db.Commands, c => c.Text.Contains("SCOPE_IDENTITY()"));
            Assert.All(db.Commands, c => Assert.Same(tx, c.Transaction));
        }

        [Fact]
        public async Task ChainedSqlStore_LockFailure_ThrowsTimeout_AndRollsBack()
        {
            var (inner, db) = Create(integrity: true);
            ScriptChain(db, _ => null, lockResult: -1);
            var store = new SqlServerChainedAuditStore(inner, Sha256AuditIntegritySigner.Instance);

            await Assert.ThrowsAsync<TimeoutException>(() => store.SaveAsync(NewEntry("1")));
            Assert.Throws<TimeoutException>(() => store.Save(NewEntry("2")));

            Assert.DoesNotContain(db.Commands, c => c.Text.Contains("INSERT") || c.Text.Contains("MERGE"));
            Assert.All(db.CreatedConnections, c => Assert.False(Assert.Single(c.Transactions).Committed));
        }

        [Fact]
        public void ChainedSqlStore_RequiresIntegrityColumns_AndDistinguishesNullAndEmptyTenant()
        {
            var (plain, _) = Create(integrity: false);
            Assert.Throws<InvalidOperationException>(() => new SqlServerChainedAuditStore(plain, Sha256AuditIntegritySigner.Instance));

            var (inner, _) = Create(integrity: true);
            var store = new SqlServerChainedAuditStore(inner, Sha256AuditIntegritySigner.Instance);
            Assert.NotEqual(store.GetLockResource(null), store.GetLockResource(string.Empty));
            Assert.Equal(store.GetLockResource("x"), store.GetLockResource("x"));
            Assert.True(store.GetLockResource("x").Length <= 255);
            Assert.Equal("AuditFlow:dbo.AuditLog:".Length + 40, store.GetLockResource("x").Length);
        }

        [Fact]
        public async Task GetChainHeadAsync_QueriesLatestChainedEntryPerTenant()
        {
            var (store, db) = Create(integrity: true);
            ScriptChain(db, tenant => tenant == "t1" ? "h1" : null);

            Assert.Equal("h1", await store.GetChainHeadAsync("t1"));
            Assert.Null(await store.GetChainHeadAsync(null));
            Assert.Contains("SELECT TOP (1) EntryHash FROM [dbo].[AuditLog] WHERE TenantId = @TenantId AND EntryHash IS NOT NULL ORDER BY Id DESC;", db.Commands[0].Text);
            Assert.Contains("WHERE TenantId IS NULL", db.Commands[1].Text);

            var (plain, _) = Create();
            await Assert.ThrowsAsync<InvalidOperationException>(() => plain.GetChainHeadAsync("t1"));
        }

        // ─── SQL Server 2012 compatibility ────────────────────────

        [Fact]
        public async Task AllNewSql_ContainsNoSqlServer2016PlusSyntax()
        {
            var (store, db) = Create(AuditStorageMode.Both, integrity: true);
            ScriptChain(db, _ => null);

            await store.SaveBatchAsync(Many(130));
            await new SqlServerChainedAuditStore(store, Sha256AuditIntegritySigner.Instance).SaveBatchAsync(Many(3));
            db.ScalarHandler = _ => 0;
            await store.PruneOlderThanAsync(T0, 10);
            db.ReaderHandler = _ => HeaderTable(1, integrity: true);
            await store.QueryAsync(new AuditQueryFilter { AfterId = 1, AfterTimestampUtc = T0 });

            var allSql = db.Commands.Select(c => c.Text).Concat(store.GetSchemaStatements()).ToList();
            foreach (var sql in allSql)
            {
                foreach (var forbidden in ForbiddenSyntax)
                    Assert.True(sql.IndexOf(forbidden, StringComparison.OrdinalIgnoreCase) < 0, "Forbidden '" + forbidden + "' in: " + sql);
            }
        }
    }
}
