using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;

namespace AuditFlow.SqlServer
{
    /// <summary>
    /// SQL Server implementation of <see cref="ITransactionalAuditStore"/> built on Dapper.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Schema: a header table (<see cref="AuditOptions.ResolvedAuditTableName"/>) and a detail table
    /// (<see cref="AuditOptions.ResolvedAuditDetailTableName"/>). The header <c>ChangesJson</c> column is written in
    /// <see cref="AuditStorageMode.SingleTableJson"/> and <see cref="AuditStorageMode.Both"/> modes; detail rows are
    /// written in <see cref="AuditStorageMode.NormalizedTables"/> and <see cref="AuditStorageMode.Both"/> modes.
    /// </para>
    /// <para>
    /// DDL is SQL Server 2012 compatible: existence checks via <c>OBJECT_ID</c>, <c>COL_LENGTH</c> and
    /// <c>sys.indexes</c>; no <c>CREATE OR ALTER</c>, <c>OPENJSON</c>, <c>TRIM</c>, <c>STRING_AGG</c> or
    /// <c>DROP ... IF EXISTS</c>. Paging uses <c>OFFSET ... FETCH</c> (SQL Server 2012+).
    /// </para>
    /// <para>
    /// Reads never issue one query per entry: headers are loaded with one query (paged queries compute the total
    /// with <c>COUNT(*) OVER()</c> in the same statement) and detail rows for the whole page are loaded with one
    /// batched <c>WHERE AuditLogId IN (...)</c> query. <c>ChangesJson</c> is parsed client-side, so no
    /// <c>OPENJSON</c> is required.
    /// </para>
    /// <para>
    /// Caller-owned connections and transactions passed to the <see cref="ITransactionalAuditStore"/> overloads are
    /// never committed, rolled back or disposed.
    /// </para>
    /// </remarks>
    public sealed class SqlServerAuditStore : ITransactionalAuditStore, IAuditRetentionStore
    {
        private const int MaxIdsPerDetailQuery = 2000;

        /// <summary>
        /// Maximum header rows per set-based <c>MERGE</c> statement. 120 rows x at most 15 parameters = 1800
        /// parameters, safely below the SQL Server limit of 2100.
        /// </summary>
        internal const int MaxHeaderRowsPerStatement = 120;

        /// <summary>Maximum detail rows per multi-row <c>INSERT</c> statement (300 rows x 5 parameters = 1500).</summary>
        internal const int MaxDetailRowsPerStatement = 300;

        private const string DiagnosticsName = nameof(SqlServerAuditStore);

        private const string HeaderColumns =
            "Id, TableName, EntityType, PrimaryKey, Action, ActorId, ActorName, TenantId, CorrelationId, AuditReason, MetadataJson, TimestampUtc, ChangesJson";

        private const string IntegrityColumns = "PrevHash, EntryHash, HashAlgorithm";

        private static readonly string[] BaseInsertColumns =
        {
            "TableName", "EntityType", "PrimaryKey", "Action", "ActorId", "ActorName", "TenantId",
            "CorrelationId", "AuditReason", "MetadataJson", "TimestampUtc", "ChangesJson"
        };

        private static readonly string[] IntegrityInsertColumns = { "PrevHash", "EntryHash", "HashAlgorithm" };

        private readonly Func<DbConnection> _connectionFactory;
        private readonly AuditOptions _options;
        private readonly string _schema;
        private readonly string _headerTable;
        private readonly string _detailTable;
        private readonly string _insertDetailSql;

        /// <summary>Creates the store from a connection string.</summary>
        public SqlServerAuditStore(string connectionString, AuditOptions? options = null)
            : this(CreateFactory(connectionString), options)
        {
        }

        /// <summary>Creates the store from a connection factory. Each call must return a new, unopened connection.</summary>
        public SqlServerAuditStore(Func<SqlConnection> connectionFactory, AuditOptions? options = null)
            : this(Upcast(connectionFactory), options)
        {
        }

        private static Func<DbConnection> Upcast(Func<SqlConnection> connectionFactory)
        {
            if (connectionFactory == null) throw new ArgumentNullException(nameof(connectionFactory));
            return connectionFactory; // delegate covariance: SqlConnection derives from DbConnection
        }

        /// <summary>
        /// Creates the store from a provider-agnostic connection factory (for example a wrapped or profiled
        /// <see cref="SqlConnection"/>). Each call must return a new, unopened connection to SQL Server.
        /// </summary>
        public SqlServerAuditStore(Func<DbConnection> connectionFactory, AuditOptions? options = null)
        {
            _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _options = options ?? new AuditOptions();

            if (string.IsNullOrWhiteSpace(_options.SchemaName))
                throw new ArgumentException("AuditOptions.SchemaName must not be empty.", nameof(options));
            if (string.IsNullOrWhiteSpace(_options.AuditTableName) || string.IsNullOrWhiteSpace(_options.AuditDetailTableName))
                throw new ArgumentException("Audit table names must not be empty.", nameof(options));

            _schema = SqlText.Quote(_options.SchemaName);
            _headerTable = _schema + "." + SqlText.Quote(_options.ResolvedAuditTableName);
            _detailTable = _schema + "." + SqlText.Quote(_options.ResolvedAuditDetailTableName);

            _insertDetailSql =
                "INSERT INTO " + _detailTable +
                " (AuditLogId, FieldName, OldValue, NewValue, IsMasked) VALUES (@AuditLogId, @FieldName, @OldValue, @NewValue, @IsMasked);";
        }

        /// <summary>Options used by this store.</summary>
        public AuditOptions Options => _options;

        /// <summary>Quoted, schema-qualified header table name.</summary>
        internal string HeaderTable => _headerTable;

        /// <summary>Creates a new, unopened connection from the configured factory.</summary>
        internal DbConnection CreateConnection() => _connectionFactory();

        private bool WritesIntegrity => _options.EnableIntegrityColumns;

        private string[] InsertColumns => WritesIntegrity ? BaseInsertColumns.Concat(IntegrityInsertColumns).ToArray() : BaseInsertColumns;

        private string SelectColumns => WritesIntegrity ? HeaderColumns + ", " + IntegrityColumns : HeaderColumns;

        private string InsertHeaderSql
        {
            get
            {
                var columns = InsertColumns;
                return "INSERT INTO " + _headerTable +
                       " (" + string.Join(", ", columns) + ")" +
                       " VALUES (" + string.Join(", ", columns.Select(c => "@" + c)) + ");" +
                       " SELECT CAST(SCOPE_IDENTITY() AS BIGINT);";
            }
        }

        // ─── Schema ───────────────────────────────────────────────

        /// <inheritdoc />
        public void EnsureCreated()
        {
            using (var conn = _connectionFactory())
            {
                conn.Open();
                foreach (var statement in GetSchemaStatements())
                {
                    conn.Execute(statement);
                }
            }
        }

        /// <inheritdoc />
        public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
        {
            using (var conn = _connectionFactory())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                foreach (var statement in GetSchemaStatements())
                {
                    await conn.ExecuteAsync(new CommandDefinition(statement, cancellationToken: cancellationToken)).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Returns the idempotent DDL statements executed by <see cref="EnsureCreated"/>, one batch each.</summary>
        public IReadOnlyList<string> GetSchemaStatements()
        {
            var schemaLiteral = SqlText.Literal(_options.SchemaName);
            var headerLiteral = SqlText.Literal(_headerTable);
            var detailLiteral = SqlText.Literal(_detailTable);
            var headerName = _options.ResolvedAuditTableName;
            var detailName = _options.ResolvedAuditDetailTableName;

            var statements = new List<string>
            {
                "IF SCHEMA_ID(" + schemaLiteral + ") IS NULL EXEC(N'CREATE SCHEMA " + _schema.Replace("'", "''") + "');",

                "IF OBJECT_ID(" + headerLiteral + ", N'U') IS NULL\n" +
                "BEGIN\n" +
                "    CREATE TABLE " + _headerTable + " (\n" +
                "        Id            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT " + SqlText.Quote("PK_" + headerName) + " PRIMARY KEY,\n" +
                "        TableName     NVARCHAR(128)  NOT NULL,\n" +
                "        EntityType    NVARCHAR(512)  NULL,\n" +
                "        PrimaryKey    NVARCHAR(256)  NOT NULL,\n" +
                "        Action        INT            NOT NULL,\n" +
                "        ActorId       NVARCHAR(256)  NULL,\n" +
                "        ActorName     NVARCHAR(256)  NULL,\n" +
                "        TenantId      NVARCHAR(128)  NULL,\n" +
                "        CorrelationId NVARCHAR(128)  NULL,\n" +
                "        AuditReason   NVARCHAR(1000) NULL,\n" +
                "        MetadataJson  NVARCHAR(MAX)  NULL,\n" +
                "        TimestampUtc  DATETIME2(7)   NOT NULL,\n" +
                "        ChangesJson   NVARCHAR(MAX)  NULL\n" +
                "    );\n" +
                "END;"
            };

            // Additive evolution for tables created by earlier versions.
            foreach (var column in new[]
            {
                ("EntityType", "NVARCHAR(512) NULL"),
                ("ActorId", "NVARCHAR(256) NULL"),
                ("ActorName", "NVARCHAR(256) NULL"),
                ("TenantId", "NVARCHAR(128) NULL"),
                ("CorrelationId", "NVARCHAR(128) NULL"),
                ("AuditReason", "NVARCHAR(1000) NULL"),
                ("MetadataJson", "NVARCHAR(MAX) NULL"),
                ("TimestampUtc", "DATETIME2(7) NULL"),
                ("ChangesJson", "NVARCHAR(MAX) NULL")
            })
            {
                statements.Add(
                    "IF COL_LENGTH(" + headerLiteral + ", " + SqlText.Literal(column.Item1) + ") IS NULL " +
                    "ALTER TABLE " + _headerTable + " ADD " + SqlText.Quote(column.Item1) + " " + column.Item2 + ";");
            }

            statements.Add(CreateIndexIfMissing(_headerTable, headerLiteral, "IX_" + headerName + "_Table_PK", "(TableName, PrimaryKey)"));
            statements.Add(CreateIndexIfMissing(_headerTable, headerLiteral, "IX_" + headerName + "_TimestampUtc", "(TimestampUtc DESC)"));
            statements.Add(CreateIndexIfMissing(_headerTable, headerLiteral, "IX_" + headerName + "_CorrelationId", "(CorrelationId)"));
            statements.Add(CreateIndexIfMissing(_headerTable, headerLiteral, "IX_" + headerName + "_Tenant_Timestamp", "(TenantId, TimestampUtc DESC)"));

            if (WritesIntegrity)
            {
                // Additive, nullable tamper-evidence columns; rows written before chaining keep NULL values.
                foreach (var column in new[]
                {
                    ("PrevHash", "NVARCHAR(128) NULL"),
                    ("EntryHash", "NVARCHAR(128) NULL"),
                    ("HashAlgorithm", "NVARCHAR(64) NULL")
                })
                {
                    statements.Add(
                        "IF COL_LENGTH(" + headerLiteral + ", " + SqlText.Literal(column.Item1) + ") IS NULL " +
                        "ALTER TABLE " + _headerTable + " ADD " + SqlText.Quote(column.Item1) + " " + column.Item2 + ";");
                }

                // Supports the chain-head lookup (latest Id per tenant).
                statements.Add(CreateIndexIfMissing(_headerTable, headerLiteral, "IX_" + headerName + "_Tenant_Id", "(TenantId, Id DESC)"));
            }

            statements.Add(
                "IF OBJECT_ID(" + detailLiteral + ", N'U') IS NULL\n" +
                "BEGIN\n" +
                "    CREATE TABLE " + _detailTable + " (\n" +
                "        Id         BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT " + SqlText.Quote("PK_" + detailName) + " PRIMARY KEY,\n" +
                "        AuditLogId BIGINT        NOT NULL,\n" +
                "        FieldName  NVARCHAR(256) NOT NULL,\n" +
                "        OldValue   NVARCHAR(MAX) NULL,\n" +
                "        NewValue   NVARCHAR(MAX) NULL,\n" +
                "        IsMasked   BIT           NOT NULL CONSTRAINT " + SqlText.Quote("DF_" + detailName + "_IsMasked") + " DEFAULT (0),\n" +
                "        CONSTRAINT " + SqlText.Quote("FK_" + detailName + "_" + headerName) + " FOREIGN KEY (AuditLogId)\n" +
                "            REFERENCES " + _headerTable + " (Id) ON DELETE CASCADE\n" +
                "    );\n" +
                "END;");

            statements.Add(
                "IF COL_LENGTH(" + detailLiteral + ", N'IsMasked') IS NULL " +
                "ALTER TABLE " + _detailTable + " ADD IsMasked BIT NOT NULL CONSTRAINT " +
                SqlText.Quote("DF_" + detailName + "_IsMasked") + " DEFAULT (0);");

            statements.Add(CreateIndexIfMissing(_detailTable, detailLiteral, "IX_" + detailName + "_AuditLogId", "(AuditLogId)"));
            return statements;
        }

        private static string CreateIndexIfMissing(string quotedTable, string tableLiteral, string indexName, string columns)
        {
            return "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = " + SqlText.Literal(indexName) +
                   " AND object_id = OBJECT_ID(" + tableLiteral + ")) " +
                   "CREATE NONCLUSTERED INDEX " + SqlText.Quote(indexName) + " ON " + quotedTable + " " + columns + ";";
        }

        // ─── Writes (store-owned connection) ──────────────────────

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
        public void SaveBatch(IEnumerable<AuditEntry> entries)
        {
            var list = Materialize(entries);
            if (list.Count == 0) return;

            var started = AuditDiagnostics.GetTimestamp();
            using (AuditDiagnostics.StartActivity("SaveBatch", DiagnosticsName))
            using (var conn = _connectionFactory())
            {
                conn.Open();
                using (var tx = conn.BeginTransaction())
                {
                    WriteBatch(conn, tx, list);
                    tx.Commit();
                }
            }
            RecordSaved(list.Count, started);
        }

        /// <inheritdoc />
        public async Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            var list = Materialize(entries);
            if (list.Count == 0) return;

            var started = AuditDiagnostics.GetTimestamp();
            using (AuditDiagnostics.StartActivity("SaveBatch", DiagnosticsName))
            using (var conn = _connectionFactory())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                using (var tx = conn.BeginTransaction())
                {
                    await WriteBatchAsync(conn, tx, list, cancellationToken).ConfigureAwait(false);
                    tx.Commit();
                }
            }
            RecordSaved(list.Count, started);
        }

        // ─── Writes (caller-owned connection) ─────────────────────

        /// <inheritdoc />
        public void Save(IDbConnection connection, IDbTransaction? transaction, AuditEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            SaveBatch(connection, transaction, new[] { entry });
        }

        /// <inheritdoc />
        public Task SaveAsync(IDbConnection connection, IDbTransaction? transaction, AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            return SaveBatchAsync(connection, transaction, new[] { entry }, cancellationToken);
        }

        /// <inheritdoc />
        public void SaveBatch(IDbConnection connection, IDbTransaction? transaction, IEnumerable<AuditEntry> entries)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            var list = Materialize(entries);
            if (list.Count == 0) return;

            var started = AuditDiagnostics.GetTimestamp();
            bool openedHere = false;
            if (connection.State == ConnectionState.Closed)
            {
                connection.Open();
                openedHere = true;
            }

            try
            {
                using (AuditDiagnostics.StartActivity("SaveBatch", DiagnosticsName))
                {
                    WriteBatch(connection, transaction, list);
                }
            }
            finally
            {
                if (openedHere) connection.Close();
            }
            RecordSaved(list.Count, started);
        }

        /// <inheritdoc />
        public async Task SaveBatchAsync(IDbConnection connection, IDbTransaction? transaction, IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            var list = Materialize(entries);
            if (list.Count == 0) return;

            var started = AuditDiagnostics.GetTimestamp();
            bool openedHere = false;
            if (connection.State == ConnectionState.Closed)
            {
                if (connection is DbConnection db)
                    await db.OpenAsync(cancellationToken).ConfigureAwait(false);
                else
                    connection.Open();
                openedHere = true;
            }

            try
            {
                using (AuditDiagnostics.StartActivity("SaveBatch", DiagnosticsName))
                {
                    await WriteBatchAsync(connection, transaction, list, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (openedHere) connection.Close();
            }
            RecordSaved(list.Count, started);
        }

        // ─── Retention ────────────────────────────────────────────

        /// <inheritdoc />
        /// <remarks>
        /// Each chunk runs in its own short transaction on a store-owned connection: up to
        /// <paramref name="batchSize"/> header identifiers older than the cutoff are collected, their detail rows are
        /// deleted in <c>DELETE TOP (@BatchSize)</c> loops, and then the headers are deleted. Chunks repeat until
        /// fewer than <paramref name="batchSize"/> headers remain.
        /// </remarks>
        public async Task<int> PruneOlderThanAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
        {
            if (batchSize < 1) throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be at least 1.");

            var sql = BuildPruneSql();
            int total = 0;
            using (AuditDiagnostics.StartActivity("Prune", DiagnosticsName))
            using (var conn = _connectionFactory())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int deleted;
                    using (var tx = conn.BeginTransaction())
                    {
                        var parameters = new DynamicParameters();
                        parameters.Add("BatchSize", batchSize, DbType.Int32);
                        parameters.Add("CutoffUtc", ToUtc(cutoffUtc), DbType.DateTime2);
                        deleted = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                            sql, parameters, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
                        tx.Commit();
                    }

                    total += deleted;
                    if (deleted < batchSize) break;
                }
            }
            return total;
        }

        internal string BuildPruneSql()
        {
            var sb = new StringBuilder();
            sb.Append("DECLARE @Ids TABLE (Id BIGINT NOT NULL PRIMARY KEY);\n");
            sb.Append("INSERT INTO @Ids (Id) SELECT TOP (@BatchSize) Id FROM ").Append(_headerTable)
              .Append(" WHERE TimestampUtc < @CutoffUtc ORDER BY Id;\n");
            if (_options.StorageMode != AuditStorageMode.SingleTableJson)
            {
                sb.Append("WHILE 1 = 1\nBEGIN\n");
                sb.Append("    DELETE TOP (@BatchSize) d FROM ").Append(_detailTable)
                  .Append(" AS d INNER JOIN @Ids AS i ON i.Id = d.AuditLogId;\n");
                sb.Append("    IF @@ROWCOUNT < @BatchSize BREAK;\n");
                sb.Append("END;\n");
            }
            sb.Append("DELETE h FROM ").Append(_headerTable).Append(" AS h INNER JOIN @Ids AS i ON i.Id = h.Id;\n");
            sb.Append("SELECT @@ROWCOUNT;");
            return sb.ToString();
        }

        // ─── Integrity chain support ──────────────────────────────

        /// <summary>
        /// Returns the <see cref="AuditEntry.EntryHash"/> of the most recently written chained entry of a tenant
        /// (highest <see cref="AuditEntry.Id"/>), or <c>null</c> when the tenant has no chained entries. Suitable as
        /// <see cref="ChainedAuditStoreOptions.HeadResolver"/>; requires <see cref="AuditOptions.EnableIntegrityColumns"/>.
        /// </summary>
        /// <param name="tenantId">Tenant identifier; <c>null</c> or empty selects entries without a tenant.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task<string?> GetChainHeadAsync(string? tenantId, CancellationToken cancellationToken = default)
        {
            RequireIntegrityColumns();
            using (var conn = _connectionFactory())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                return await ReadChainHeadAsync(conn, null, tenantId, cancellationToken).ConfigureAwait(false);
            }
        }

        internal void RequireIntegrityColumns()
        {
            if (!WritesIntegrity)
                throw new InvalidOperationException("AuditOptions.EnableIntegrityColumns must be true to use integrity chaining with SQL Server.");
        }

        internal string BuildChainHeadSql(string? tenantId)
        {
            return "SELECT TOP (1) EntryHash FROM " + _headerTable +
                   (tenantId == null ? " WHERE TenantId IS NULL" : " WHERE TenantId = @TenantId") +
                   " AND EntryHash IS NOT NULL ORDER BY Id DESC;";
        }

        internal Task<string?> ReadChainHeadAsync(IDbConnection conn, IDbTransaction? tx, string? tenantId, CancellationToken cancellationToken)
        {
            var parameters = new DynamicParameters();
            if (tenantId != null) parameters.Add("TenantId", tenantId, DbType.String, size: 128);
            return conn.ExecuteScalarAsync<string?>(new CommandDefinition(BuildChainHeadSql(tenantId), parameters, tx, cancellationToken: cancellationToken));
        }

        internal string? ReadChainHead(IDbConnection conn, IDbTransaction? tx, string? tenantId)
        {
            var parameters = new DynamicParameters();
            if (tenantId != null) parameters.Add("TenantId", tenantId, DbType.String, size: 128);
            return conn.ExecuteScalar<string?>(BuildChainHeadSql(tenantId), parameters, tx);
        }

        // ─── Reads ────────────────────────────────────────────────

        /// <inheritdoc />
        public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey)
        {
            var sql = "SELECT " + SelectColumns + " FROM " + _headerTable +
                      " WHERE TableName = @TableName AND PrimaryKey = @PrimaryKey ORDER BY TimestampUtc DESC, Id DESC;";
            using (var conn = _connectionFactory())
            {
                conn.Open();
                var rows = conn.Query<HeaderRow>(sql, new { TableName = tableName, PrimaryKey = primaryKey }).ToList();
                return Materialize(conn, rows);
            }
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default)
        {
            var sql = "SELECT " + SelectColumns + " FROM " + _headerTable +
                      " WHERE TableName = @TableName AND PrimaryKey = @PrimaryKey ORDER BY TimestampUtc DESC, Id DESC;";
            using (var conn = _connectionFactory())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                var rows = (await conn.QueryAsync<HeaderRow>(new CommandDefinition(
                    sql, new { TableName = tableName, PrimaryKey = primaryKey }, cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();
                return await MaterializeAsync(conn, rows, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc />
        public IReadOnlyList<AuditEntry> GetTableHistory(string tableName, int top = 100)
        {
            if (top <= 0) return Array.Empty<AuditEntry>();
            var sql = "SELECT TOP (@Top) " + SelectColumns + " FROM " + _headerTable +
                      " WHERE TableName = @TableName ORDER BY TimestampUtc DESC, Id DESC;";
            using (var conn = _connectionFactory())
            {
                conn.Open();
                var rows = conn.Query<HeaderRow>(sql, new { TableName = tableName, Top = top }).ToList();
                return Materialize(conn, rows);
            }
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<AuditEntry>> GetTableHistoryAsync(string tableName, int top = 100, CancellationToken cancellationToken = default)
        {
            if (top <= 0) return Array.Empty<AuditEntry>();
            var sql = "SELECT TOP (@Top) " + SelectColumns + " FROM " + _headerTable +
                      " WHERE TableName = @TableName ORDER BY TimestampUtc DESC, Id DESC;";
            using (var conn = _connectionFactory())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                var rows = (await conn.QueryAsync<HeaderRow>(new CommandDefinition(
                    sql, new { TableName = tableName, Top = top }, cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();
                return await MaterializeAsync(conn, rows, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc />
        public async Task<PagedAuditResult<AuditEntry>> QueryAsync(AuditQueryFilter filter, CancellationToken cancellationToken = default)
        {
            if (filter == null) throw new ArgumentNullException(nameof(filter));
            filter.ValidateCursor();

            var where = new StringBuilder();
            var parameters = new DynamicParameters();
            AddCondition(where, parameters, "TenantId", filter.TenantId);
            AddCondition(where, parameters, "TableName", filter.TableName);
            AddCondition(where, parameters, "PrimaryKey", filter.PrimaryKey);
            AddCondition(where, parameters, "ActorId", filter.ActorId);
            AddCondition(where, parameters, "CorrelationId", filter.CorrelationId);
            if (filter.Action.HasValue)
            {
                Append(where, "Action = @Action");
                parameters.Add("Action", (int)filter.Action.Value, DbType.Int32);
            }
            if (filter.FromUtc.HasValue)
            {
                Append(where, "TimestampUtc >= @FromUtc");
                parameters.Add("FromUtc", filter.FromUtc.Value, DbType.DateTime2);
            }
            if (filter.ToUtc.HasValue)
            {
                Append(where, "TimestampUtc < @ToUtc");
                parameters.Add("ToUtc", filter.ToUtc.Value, DbType.DateTime2);
            }
            if (filter.IsKeyset)
            {
                return await QueryKeysetAsync(filter, where, parameters, cancellationToken).ConfigureAwait(false);
            }

            parameters.Add("Skip", filter.Skip, DbType.Int32);
            parameters.Add("Take", filter.PageSize, DbType.Int32);

            var whereSql = where.Length == 0 ? string.Empty : " WHERE " + where;

            // COUNT(*) OVER() (SQL Server 2005+) returns the total with the page, so a page with details costs two
            // round trips: headers + one batched detail query.
            var pageSql = "SELECT " + SelectColumns + ", COUNT(*) OVER() AS TotalCount FROM " + _headerTable + whereSql +
                          " ORDER BY TimestampUtc DESC, Id DESC OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;";

            using (var conn = _connectionFactory())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                var rows = (await conn.QueryAsync<HeaderRow>(new CommandDefinition(pageSql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();

                int total;
                if (rows.Count > 0)
                {
                    total = rows[0].TotalCount;
                }
                else if (filter.Skip == 0)
                {
                    total = 0;
                }
                else
                {
                    // Page beyond the last row: the window total is unavailable, so count separately (no details to load).
                    var countSql = "SELECT COUNT(*) FROM " + _headerTable + whereSql + ";";
                    total = await conn.ExecuteScalarAsync<int>(new CommandDefinition(countSql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
                }

                var items = await MaterializeAsync(conn, rows, cancellationToken).ConfigureAwait(false);
                return new PagedAuditResult<AuditEntry>(items, total, filter.Page, filter.PageSize);
            }
        }

        /// <summary>
        /// Keyset page: no <c>COUNT(*) OVER()</c>; fetches <c>PageSize + 1</c> rows strictly after the cursor in
        /// <c>TimestampUtc DESC, Id DESC</c> order and uses the extra row only to determine <c>HasMore</c>.
        /// </summary>
        private async Task<PagedAuditResult<AuditEntry>> QueryKeysetAsync(
            AuditQueryFilter filter, StringBuilder where, DynamicParameters parameters, CancellationToken cancellationToken)
        {
            Append(where, "(TimestampUtc < @AfterTimestampUtc OR (TimestampUtc = @AfterTimestampUtc AND Id < @AfterId))");
            parameters.Add("AfterTimestampUtc", ToUtc(filter.AfterTimestampUtc!.Value), DbType.DateTime2);
            parameters.Add("AfterId", filter.AfterId!.Value, DbType.Int64);
            parameters.Add("Take", filter.PageSize + 1, DbType.Int32);

            var sql = "SELECT TOP (@Take) " + SelectColumns + " FROM " + _headerTable + " WHERE " + where +
                      " ORDER BY TimestampUtc DESC, Id DESC;";

            using (var conn = _connectionFactory())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                var rows = (await conn.QueryAsync<HeaderRow>(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();
                bool hasMore = rows.Count > filter.PageSize;
                if (hasMore) rows.RemoveRange(filter.PageSize, rows.Count - filter.PageSize);

                var items = await MaterializeAsync(conn, rows, cancellationToken).ConfigureAwait(false);
                return new PagedAuditResult<AuditEntry>(items, items.Count, filter.Page, filter.PageSize, hasMore);
            }
        }

        // ─── Internals ────────────────────────────────────────────

        private bool WritesJson => _options.StorageMode != AuditStorageMode.NormalizedTables;

        private bool WritesDetails => _options.StorageMode != AuditStorageMode.SingleTableJson;

        private static List<AuditEntry> Materialize(IEnumerable<AuditEntry> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            return entries.Where(e => e != null).ToList();
        }

        private static void RecordSaved(int count, long started)
        {
            AuditDiagnostics.RecordBatchDuration(DiagnosticsName, AuditDiagnostics.GetElapsed(started));
            AuditDiagnostics.RecordEntriesSaved(DiagnosticsName, count);
        }

        /// <summary>
        /// Writes a batch: a single entry uses <c>INSERT ... SCOPE_IDENTITY()</c>; several entries use set-based
        /// <c>MERGE ... OUTPUT</c> header statements and multi-row detail inserts.
        /// </summary>
        internal void WriteBatch(IDbConnection conn, IDbTransaction? tx, List<AuditEntry> list)
        {
            if (list.Count == 1)
            {
                WriteEntry(conn, tx, list[0]);
                return;
            }

            for (int offset = 0; offset < list.Count; offset += MaxHeaderRowsPerStatement)
            {
                int count = Math.Min(MaxHeaderRowsPerStatement, list.Count - offset);
                var command = BuildHeaderMerge(list, offset, count);
                var map = conn.Query<IdentityMapRow>(command.Sql, command.Parameters, tx).ToList();
                ApplyIdentityMap(list, offset, count, map);
            }

            if (!WritesDetails) return;
            foreach (var chunk in ChunkDetails(list))
            {
                var command = BuildDetailInsert(chunk);
                conn.Execute(command.Sql, command.Parameters, tx);
            }
        }

        internal async Task WriteBatchAsync(IDbConnection conn, IDbTransaction? tx, List<AuditEntry> list, CancellationToken cancellationToken)
        {
            if (list.Count == 1)
            {
                await WriteEntryAsync(conn, tx, list[0], cancellationToken).ConfigureAwait(false);
                return;
            }

            for (int offset = 0; offset < list.Count; offset += MaxHeaderRowsPerStatement)
            {
                int count = Math.Min(MaxHeaderRowsPerStatement, list.Count - offset);
                var command = BuildHeaderMerge(list, offset, count);
                var map = (await conn.QueryAsync<IdentityMapRow>(new CommandDefinition(
                    command.Sql, command.Parameters, tx, cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();
                ApplyIdentityMap(list, offset, count, map);
            }

            if (!WritesDetails) return;
            foreach (var chunk in ChunkDetails(list))
            {
                var command = BuildDetailInsert(chunk);
                await conn.ExecuteAsync(new CommandDefinition(
                    command.Sql, command.Parameters, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            }
        }

        private void WriteEntry(IDbConnection conn, IDbTransaction? tx, AuditEntry entry)
        {
            entry.Id = conn.ExecuteScalar<long>(InsertHeaderSql, BuildHeaderParameters(entry), tx);
            if (WritesDetails && entry.Changes.Count > 0)
                conn.Execute(_insertDetailSql, BuildDetailParameters(entry), tx);
        }

        private async Task WriteEntryAsync(IDbConnection conn, IDbTransaction? tx, AuditEntry entry, CancellationToken cancellationToken)
        {
            entry.Id = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                InsertHeaderSql, BuildHeaderParameters(entry), tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            if (WritesDetails && entry.Changes.Count > 0)
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    _insertDetailSql, BuildDetailParameters(entry), tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Builds one set-based header insert. <c>MERGE ... ON 1 = 0</c> inserts every source row and, unlike
        /// <c>INSERT ... OUTPUT</c>, allows <c>OUTPUT</c> to reference the source column <c>BatchIndex</c>, so every
        /// generated identity is correlated with its entry exactly (SQL Server 2008+; no TVP or JSON required).
        /// </summary>
        internal (string Sql, DynamicParameters Parameters) BuildHeaderMerge(List<AuditEntry> list, int offset, int count)
        {
            var columns = InsertColumns;
            var parameters = new DynamicParameters();
            var sb = new StringBuilder(256 + count * columns.Length * 16);
            sb.Append("DECLARE @Map TABLE (BatchIndex INT NOT NULL PRIMARY KEY, Id BIGINT NOT NULL);\n");
            sb.Append("MERGE INTO ").Append(_headerTable).Append(" AS tgt\nUSING (VALUES ");
            for (int i = 0; i < count; i++)
            {
                var suffix = i.ToString(CultureInfo.InvariantCulture);
                if (i > 0) sb.Append(", ");
                sb.Append('(').Append(suffix);
                foreach (var column in columns) sb.Append(", @").Append(column).Append(suffix);
                sb.Append(')');
                AddHeaderParameters(parameters, list[offset + i], suffix);
            }
            sb.Append(")\n    AS src (BatchIndex, ").Append(string.Join(", ", columns)).Append(")\n");
            sb.Append("ON 1 = 0\n");
            sb.Append("WHEN NOT MATCHED THEN\n    INSERT (").Append(string.Join(", ", columns)).Append(")\n");
            sb.Append("    VALUES (").Append(string.Join(", ", columns.Select(c => "src." + c))).Append(")\n");
            sb.Append("OUTPUT src.BatchIndex, INSERTED.Id INTO @Map (BatchIndex, Id);\n");
            sb.Append("SELECT BatchIndex, Id FROM @Map ORDER BY BatchIndex;");
            return (sb.ToString(), parameters);
        }

        internal (string Sql, DynamicParameters Parameters) BuildDetailInsert(List<KeyValuePair<long, FieldChange>> rows)
        {
            var parameters = new DynamicParameters();
            var sb = new StringBuilder(128 + rows.Count * 64);
            sb.Append("INSERT INTO ").Append(_detailTable).Append(" (AuditLogId, FieldName, OldValue, NewValue, IsMasked) VALUES ");
            for (int i = 0; i < rows.Count; i++)
            {
                var s = i.ToString(CultureInfo.InvariantCulture);
                if (i > 0) sb.Append(", ");
                sb.Append("(@AuditLogId").Append(s).Append(", @FieldName").Append(s).Append(", @OldValue").Append(s)
                  .Append(", @NewValue").Append(s).Append(", @IsMasked").Append(s).Append(')');

                var change = rows[i].Value;
                parameters.Add("AuditLogId" + s, rows[i].Key, DbType.Int64);
                parameters.Add("FieldName" + s, change.FieldName ?? string.Empty, DbType.String, size: 256);
                parameters.Add("OldValue" + s, change.OldValue, DbType.String, size: -1);
                parameters.Add("NewValue" + s, change.NewValue, DbType.String, size: -1);
                parameters.Add("IsMasked" + s, change.IsMasked, DbType.Boolean);
            }
            sb.Append(';');
            return (sb.ToString(), parameters);
        }

        private static IEnumerable<List<KeyValuePair<long, FieldChange>>> ChunkDetails(List<AuditEntry> list)
        {
            var buffer = new List<KeyValuePair<long, FieldChange>>(MaxDetailRowsPerStatement);
            foreach (var entry in list)
            {
                foreach (var change in entry.Changes)
                {
                    if (change == null) continue;
                    buffer.Add(new KeyValuePair<long, FieldChange>(entry.Id, change));
                    if (buffer.Count == MaxDetailRowsPerStatement)
                    {
                        yield return buffer;
                        buffer = new List<KeyValuePair<long, FieldChange>>(MaxDetailRowsPerStatement);
                    }
                }
            }
            if (buffer.Count > 0) yield return buffer;
        }

        private static void ApplyIdentityMap(List<AuditEntry> list, int offset, int count, List<IdentityMapRow> map)
        {
            if (map.Count != count)
            {
                throw new InvalidOperationException(
                    "The batched header insert returned " + map.Count.ToString(CultureInfo.InvariantCulture) +
                    " identities for " + count.ToString(CultureInfo.InvariantCulture) + " rows.");
            }

            var seen = new bool[count];
            foreach (var row in map)
            {
                if (row.BatchIndex < 0 || row.BatchIndex >= count || seen[row.BatchIndex])
                    throw new InvalidOperationException("The batched header insert returned an invalid BatchIndex " + row.BatchIndex.ToString(CultureInfo.InvariantCulture) + ".");
                seen[row.BatchIndex] = true;
                list[offset + row.BatchIndex].Id = row.Id;
            }
        }

        private DynamicParameters BuildHeaderParameters(AuditEntry entry)
        {
            var p = new DynamicParameters();
            AddHeaderParameters(p, entry, string.Empty);
            return p;
        }

        private void AddHeaderParameters(DynamicParameters p, AuditEntry entry, string suffix)
        {
            p.Add("TableName" + suffix, entry.TableName ?? string.Empty, DbType.String, size: 128);
            p.Add("EntityType" + suffix, entry.EntityType, DbType.String, size: 512);
            p.Add("PrimaryKey" + suffix, entry.PrimaryKey ?? string.Empty, DbType.String, size: 256);
            p.Add("Action" + suffix, (int)entry.Action, DbType.Int32);
            p.Add("ActorId" + suffix, entry.ActorId, DbType.String, size: 256);
            p.Add("ActorName" + suffix, entry.ActorName, DbType.String, size: 256);
            p.Add("TenantId" + suffix, entry.TenantId, DbType.String, size: 128);
            p.Add("CorrelationId" + suffix, entry.CorrelationId, DbType.String, size: 128);
            p.Add("AuditReason" + suffix, entry.AuditReason, DbType.String, size: 1000);
            p.Add("MetadataJson" + suffix, entry.MetadataJson, DbType.String, size: -1);
            p.Add("TimestampUtc" + suffix, ToUtc(entry.TimestampUtc), DbType.DateTime2);
            p.Add("ChangesJson" + suffix, WritesJson ? entry.ChangesJson : null, DbType.String, size: -1);
            if (WritesIntegrity)
            {
                p.Add("PrevHash" + suffix, entry.PrevHash, DbType.String, size: 128);
                p.Add("EntryHash" + suffix, entry.EntryHash, DbType.String, size: 128);
                p.Add("HashAlgorithm" + suffix, entry.HashAlgorithm, DbType.String, size: 64);
            }
        }

        private static IEnumerable<object> BuildDetailParameters(AuditEntry entry)
        {
            return entry.Changes.Where(c => c != null).Select(c => (object)new
            {
                AuditLogId = entry.Id,
                c.FieldName,
                c.OldValue,
                c.NewValue,
                c.IsMasked
            }).ToList();
        }

        private IReadOnlyList<AuditEntry> Materialize(DbConnection conn, List<HeaderRow> rows)
        {
            var entries = rows.Select(ToEntry).ToList();
            if (entries.Count == 0) return entries;

            if (WritesDetails)
            {
                var details = new List<DetailRow>();
                foreach (var chunk in Chunk(entries.Select(e => e.Id)))
                {
                    details.AddRange(conn.Query<DetailRow>(DetailSql, new { Ids = chunk }));
                }
                AttachDetails(entries, details);
            }
            return entries;
        }

        private async Task<IReadOnlyList<AuditEntry>> MaterializeAsync(DbConnection conn,List<HeaderRow> rows, CancellationToken cancellationToken)
        {
            var entries = rows.Select(ToEntry).ToList();
            if (entries.Count == 0) return entries;

            if (WritesDetails)
            {
                var details = new List<DetailRow>();
                foreach (var chunk in Chunk(entries.Select(e => e.Id)))
                {
                    details.AddRange(await conn.QueryAsync<DetailRow>(new CommandDefinition(
                        DetailSql, new { Ids = chunk }, cancellationToken: cancellationToken)).ConfigureAwait(false));
                }
                AttachDetails(entries, details);
            }
            return entries;
        }

        private string DetailSql =>
            "SELECT AuditLogId, FieldName, OldValue, NewValue, IsMasked FROM " + _detailTable +
            " WHERE AuditLogId IN @Ids ORDER BY AuditLogId, Id;";

        private static void AttachDetails(List<AuditEntry> entries, List<DetailRow> details)
        {
            var byId = details.ToLookup(d => d.AuditLogId);
            foreach (var entry in entries)
            {
                if (!byId.Contains(entry.Id)) continue; // keep changes parsed from ChangesJson, if any
                entry.Changes = byId[entry.Id]
                    .Select(d => new FieldChange(d.FieldName ?? string.Empty, d.OldValue, d.NewValue, d.IsMasked))
                    .ToList();
            }
        }

        private static AuditEntry ToEntry(HeaderRow row)
        {
            var entry = new AuditEntry
            {
                Id = row.Id,
                TableName = row.TableName ?? string.Empty,
                EntityType = row.EntityType,
                PrimaryKey = row.PrimaryKey ?? string.Empty,
                Action = (AuditAction)row.Action,
                ActorId = row.ActorId,
                ActorName = row.ActorName,
                TenantId = row.TenantId,
                CorrelationId = row.CorrelationId,
                AuditReason = row.AuditReason,
                MetadataJson = row.MetadataJson,
                TimestampUtc = DateTime.SpecifyKind(row.TimestampUtc ?? DateTime.MinValue, DateTimeKind.Utc),
                PrevHash = row.PrevHash,
                EntryHash = row.EntryHash,
                HashAlgorithm = row.HashAlgorithm
            };

            if (!string.IsNullOrEmpty(row.ChangesJson) && AuditEntry.TryParseChangesJson(row.ChangesJson, out var changes))
                entry.Changes = changes;
            return entry;
        }

        private static IEnumerable<long[]> Chunk(IEnumerable<long> ids)
        {
            var buffer = new List<long>(MaxIdsPerDetailQuery);
            foreach (var id in ids)
            {
                buffer.Add(id);
                if (buffer.Count == MaxIdsPerDetailQuery)
                {
                    yield return buffer.ToArray();
                    buffer.Clear();
                }
            }
            if (buffer.Count > 0) yield return buffer.ToArray();
        }

        private static void AddCondition(StringBuilder where, DynamicParameters parameters, string column, string? value)
        {
            if (value == null) return;
            Append(where, column + " = @" + column);
            parameters.Add(column, value, DbType.String);
        }

        private static void Append(StringBuilder where, string condition)
        {
            if (where.Length > 0) where.Append(" AND ");
            where.Append(condition);
        }

        private static DateTime ToUtc(DateTime value)
        {
            return value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        private static Func<SqlConnection> CreateFactory(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new ArgumentException("Connection string must not be empty.", nameof(connectionString));
            return () => new SqlConnection(connectionString);
        }

        private sealed class HeaderRow
        {
            public long Id { get; set; }
            public string? TableName { get; set; }
            public string? EntityType { get; set; }
            public string? PrimaryKey { get; set; }
            public int Action { get; set; }
            public string? ActorId { get; set; }
            public string? ActorName { get; set; }
            public string? TenantId { get; set; }
            public string? CorrelationId { get; set; }
            public string? AuditReason { get; set; }
            public string? MetadataJson { get; set; }
            public DateTime? TimestampUtc { get; set; }
            public string? ChangesJson { get; set; }
            public string? PrevHash { get; set; }
            public string? EntryHash { get; set; }
            public string? HashAlgorithm { get; set; }
            public int TotalCount { get; set; }
        }

        private sealed class IdentityMapRow
        {
            public int BatchIndex { get; set; }
            public long Id { get; set; }
        }

        private sealed class DetailRow
        {
            public long AuditLogId { get; set; }
            public string? FieldName { get; set; }
            public string? OldValue { get; set; }
            public string? NewValue { get; set; }
            public bool IsMasked { get; set; }
        }
    }

    /// <summary>T-SQL quoting helpers.</summary>
    internal static class SqlText
    {
        /// <summary>Quotes an identifier with brackets, escaping closing brackets.</summary>
        public static string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

        /// <summary>Renders an N-prefixed string literal, escaping single quotes.</summary>
        public static string Literal(string value) => "N'" + value.Replace("'", "''") + "'";
    }
}
