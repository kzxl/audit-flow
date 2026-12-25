using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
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
    public sealed class SqlServerAuditStore : ITransactionalAuditStore
    {
        private const int MaxIdsPerDetailQuery = 2000;

        private const string HeaderColumns =
            "Id, TableName, EntityType, PrimaryKey, Action, ActorId, ActorName, TenantId, CorrelationId, AuditReason, MetadataJson, TimestampUtc, ChangesJson";

        private readonly Func<DbConnection> _connectionFactory;
        private readonly AuditOptions _options;
        private readonly string _schema;
        private readonly string _headerTable;
        private readonly string _detailTable;
        private readonly string _insertHeaderSql;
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

            _insertHeaderSql =
                "INSERT INTO " + _headerTable +
                " (TableName, EntityType, PrimaryKey, Action, ActorId, ActorName, TenantId, CorrelationId, AuditReason, MetadataJson, TimestampUtc, ChangesJson)" +
                " VALUES (@TableName, @EntityType, @PrimaryKey, @Action, @ActorId, @ActorName, @TenantId, @CorrelationId, @AuditReason, @MetadataJson, @TimestampUtc, @ChangesJson);" +
                " SELECT CAST(SCOPE_IDENTITY() AS BIGINT);";

            _insertDetailSql =
                "INSERT INTO " + _detailTable +
                " (AuditLogId, FieldName, OldValue, NewValue, IsMasked) VALUES (@AuditLogId, @FieldName, @OldValue, @NewValue, @IsMasked);";
        }

        /// <summary>Options used by this store.</summary>
        public AuditOptions Options => _options;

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

            using (var conn = _connectionFactory())
            {
                conn.Open();
                using (var tx = conn.BeginTransaction())
                {
                    foreach (var entry in list) WriteEntry(conn, tx, entry);
                    tx.Commit();
                }
            }
        }

        /// <inheritdoc />
        public async Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            var list = Materialize(entries);
            if (list.Count == 0) return;

            using (var conn = _connectionFactory())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                using (var tx = conn.BeginTransaction())
                {
                    foreach (var entry in list)
                    {
                        await WriteEntryAsync(conn, tx, entry, cancellationToken).ConfigureAwait(false);
                    }
                    tx.Commit();
                }
            }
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

            bool openedHere = false;
            if (connection.State == ConnectionState.Closed)
            {
                connection.Open();
                openedHere = true;
            }

            try
            {
                foreach (var entry in list) WriteEntry(connection, transaction, entry);
            }
            finally
            {
                if (openedHere) connection.Close();
            }
        }

        /// <inheritdoc />
        public async Task SaveBatchAsync(IDbConnection connection, IDbTransaction? transaction, IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            var list = Materialize(entries);
            if (list.Count == 0) return;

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
                foreach (var entry in list)
                {
                    await WriteEntryAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (openedHere) connection.Close();
            }
        }

        // ─── Reads ────────────────────────────────────────────────

        /// <inheritdoc />
        public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey)
        {
            var sql = "SELECT " + HeaderColumns + " FROM " + _headerTable +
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
            var sql = "SELECT " + HeaderColumns + " FROM " + _headerTable +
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
            var sql = "SELECT TOP (@Top) " + HeaderColumns + " FROM " + _headerTable +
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
            var sql = "SELECT TOP (@Top) " + HeaderColumns + " FROM " + _headerTable +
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
            parameters.Add("Skip", filter.Skip, DbType.Int32);
            parameters.Add("Take", filter.PageSize, DbType.Int32);

            var whereSql = where.Length == 0 ? string.Empty : " WHERE " + where;

            // COUNT(*) OVER() (SQL Server 2005+) returns the total with the page, so a page with details costs two
            // round trips: headers + one batched detail query.
            var pageSql = "SELECT " + HeaderColumns + ", COUNT(*) OVER() AS TotalCount FROM " + _headerTable + whereSql +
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

        // ─── Internals ────────────────────────────────────────────

        private bool WritesJson => _options.StorageMode != AuditStorageMode.NormalizedTables;

        private bool WritesDetails => _options.StorageMode != AuditStorageMode.SingleTableJson;

        private static List<AuditEntry> Materialize(IEnumerable<AuditEntry> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            return entries.Where(e => e != null).ToList();
        }

        private void WriteEntry(IDbConnection conn, IDbTransaction? tx, AuditEntry entry)
        {
            entry.Id = conn.ExecuteScalar<long>(_insertHeaderSql, BuildHeaderParameters(entry), tx);
            if (WritesDetails && entry.Changes.Count > 0)
                conn.Execute(_insertDetailSql, BuildDetailParameters(entry), tx);
        }

        private async Task WriteEntryAsync(IDbConnection conn, IDbTransaction? tx, AuditEntry entry, CancellationToken cancellationToken)
        {
            entry.Id = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                _insertHeaderSql, BuildHeaderParameters(entry), tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            if (WritesDetails && entry.Changes.Count > 0)
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    _insertDetailSql, BuildDetailParameters(entry), tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            }
        }

        private DynamicParameters BuildHeaderParameters(AuditEntry entry)
        {
            var p = new DynamicParameters();
            p.Add("TableName", entry.TableName ?? string.Empty, DbType.String, size: 128);
            p.Add("EntityType", entry.EntityType, DbType.String, size: 512);
            p.Add("PrimaryKey", entry.PrimaryKey ?? string.Empty, DbType.String, size: 256);
            p.Add("Action", (int)entry.Action, DbType.Int32);
            p.Add("ActorId", entry.ActorId, DbType.String, size: 256);
            p.Add("ActorName", entry.ActorName, DbType.String, size: 256);
            p.Add("TenantId", entry.TenantId, DbType.String, size: 128);
            p.Add("CorrelationId", entry.CorrelationId, DbType.String, size: 128);
            p.Add("AuditReason", entry.AuditReason, DbType.String, size: 1000);
            p.Add("MetadataJson", entry.MetadataJson, DbType.String, size: -1);
            p.Add("TimestampUtc", ToUtc(entry.TimestampUtc), DbType.DateTime2);
            p.Add("ChangesJson", WritesJson ? entry.ChangesJson : null, DbType.String, size: -1);
            return p;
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
                TimestampUtc = DateTime.SpecifyKind(row.TimestampUtc ?? DateTime.MinValue, DateTimeKind.Utc)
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
            public int TotalCount { get; set; }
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
