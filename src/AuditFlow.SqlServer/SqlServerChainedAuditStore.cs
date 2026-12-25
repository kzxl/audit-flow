using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;

namespace AuditFlow.SqlServer
{
    /// <summary>
    /// Configuration for <see cref="SqlServerChainedAuditStore"/>.
    /// </summary>
    public sealed class SqlServerChainedAuditStoreOptions
    {
        private int _lockTimeoutMilliseconds = 30_000;

        /// <summary>
        /// Maximum time to wait for the per-tenant chain lock, in milliseconds. Range 0..int.MaxValue
        /// (0 = fail immediately when the lock is held). Default: 30000.
        /// </summary>
        public int LockTimeoutMilliseconds
        {
            get => _lockTimeoutMilliseconds;
            set => _lockTimeoutMilliseconds = value < 0 ? 0 : value;
        }
    }

    /// <summary>
    /// Multi-node safe tamper-evidence chaining for <see cref="SqlServerAuditStore"/>. Every write runs inside a
    /// transaction that first takes an exclusive application lock per tenant with
    /// <c>sp_getapplock @LockOwner = 'Transaction'</c> (resource <c>AuditFlow:{table}:{sha1(tenant)}</c>), then reads
    /// the current chain head from the table, seals the entries (see <see cref="AuditIntegrity.Seal"/>) and inserts
    /// them. The lock is released by SQL Server when the transaction commits or rolls back, so concurrent writers on
    /// any number of nodes extend the chain strictly sequentially.
    /// </summary>
    /// <remarks>
    /// Requires <see cref="AuditOptions.EnableIntegrityColumns"/>. Caller-owned writes
    /// (<see cref="ITransactionalAuditStore"/> overloads) require a non-null transaction; it is never committed,
    /// rolled back or disposed. Entries are chained per <see cref="AuditEntry.TenantId"/>.
    /// </remarks>
    public sealed class SqlServerChainedAuditStore : ITransactionalAuditStore, IAuditRetentionStore
    {
        private const int MaxResourceLength = 255;

        private readonly SqlServerAuditStore _inner;
        private readonly IAuditIntegritySigner _signer;
        private readonly SqlServerChainedAuditStoreOptions _options;
        private readonly string _resourcePrefix;

        /// <summary>Creates the store.</summary>
        public SqlServerChainedAuditStore(SqlServerAuditStore inner, IAuditIntegritySigner signer, SqlServerChainedAuditStoreOptions? options = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _signer = signer ?? throw new ArgumentNullException(nameof(signer));
            _options = options ?? new SqlServerChainedAuditStoreOptions();
            _inner.RequireIntegrityColumns();

            var table = inner.Options.SchemaName + "." + inner.Options.ResolvedAuditTableName;
            var prefix = "AuditFlow:" + table + ":";
            const int hashLength = 40; // SHA-1 hex
            if (prefix.Length + hashLength > MaxResourceLength)
                prefix = prefix.Substring(0, MaxResourceLength - hashLength - 1) + ":";
            _resourcePrefix = prefix;
        }

        /// <summary>Underlying SQL Server store.</summary>
        public SqlServerAuditStore Inner => _inner;

        /// <summary>Signer used to compute entry hashes.</summary>
        public IAuditIntegritySigner Signer => _signer;

        /// <summary>Returns the application lock resource name used for a tenant.</summary>
        public string GetLockResource(string? tenantId)
        {
            // A distinct marker keeps the NULL tenant apart from the empty-string tenant.
            var key = Key(tenantId);
#pragma warning disable CA5350 // SHA-1 only derives a fixed-length lock name; it provides no security property here.
            using (var sha1 = SHA1.Create())
            {
                var bytes = sha1.ComputeHash(Encoding.UTF8.GetBytes(key));
                var sb = new StringBuilder(_resourcePrefix, _resourcePrefix.Length + bytes.Length * 2);
                foreach (var b in bytes) sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
                return sb.ToString();
            }
#pragma warning restore CA5350
        }

        internal static string AppLockSql =>
            "DECLARE @Result INT;\n" +
            "EXEC @Result = sp_getapplock @Resource = @Resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @LockTimeout;\n" +
            "SELECT @Result;";

        // ─── Writes (store-owned connection) ──────────────────────

        /// <inheritdoc />
        public void EnsureCreated() => _inner.EnsureCreated();

        /// <inheritdoc />
        public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) => _inner.EnsureCreatedAsync(cancellationToken);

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

            using (var conn = _inner.CreateConnection())
            {
                conn.Open();
                using (var tx = conn.BeginTransaction())
                {
                    SealAndWrite(conn, tx, list);
                    tx.Commit();
                }
            }
        }

        /// <inheritdoc />
        public async Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            var list = Materialize(entries);
            if (list.Count == 0) return;

            using (var conn = _inner.CreateConnection())
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                using (var tx = conn.BeginTransaction())
                {
                    await SealAndWriteAsync(conn, tx, list, cancellationToken).ConfigureAwait(false);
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
            var tx = RequireTransaction(transaction);
            var list = Materialize(entries);
            if (list.Count == 0) return;
            SealAndWrite(connection, tx, list);
        }

        /// <inheritdoc />
        public Task SaveBatchAsync(IDbConnection connection, IDbTransaction? transaction, IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            var tx = RequireTransaction(transaction);
            var list = Materialize(entries);
            if (list.Count == 0) return Task.CompletedTask;
            return SealAndWriteAsync(connection, tx, list, cancellationToken);
        }

        // ─── Reads and retention (delegated) ──────────────────────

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

        /// <inheritdoc />
        /// <remarks>
        /// Pruning removes the oldest entries of each chain. Verify the remaining segment with
        /// <see cref="AuditChainVerifier.Verify(IEnumerable{AuditEntry}, IAuditIntegritySigner)"/>, which accepts the
        /// first entry's previous hash as the anchor.
        /// </remarks>
        public Task<int> PruneOlderThanAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
            => _inner.PruneOlderThanAsync(cutoffUtc, batchSize, cancellationToken);

        // ─── Internals ────────────────────────────────────────────

        private void SealAndWrite(IDbConnection conn, IDbTransaction tx, List<AuditEntry> list)
        {
            var heads = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var tenant in OrderedTenants(list))
            {
                AcquireLock(conn, tx, tenant);
                heads[Key(tenant)] = _inner.ReadChainHead(conn, tx, tenant);
            }
            Seal(list, heads);
            _inner.WriteBatch(conn, tx, list);
        }

        private async Task SealAndWriteAsync(IDbConnection conn, IDbTransaction tx, List<AuditEntry> list, CancellationToken cancellationToken)
        {
            var heads = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var tenant in OrderedTenants(list))
            {
                await AcquireLockAsync(conn, tx, tenant, cancellationToken).ConfigureAwait(false);
                heads[Key(tenant)] = await _inner.ReadChainHeadAsync(conn, tx, tenant, cancellationToken).ConfigureAwait(false);
            }
            Seal(list, heads);
            await _inner.WriteBatchAsync(conn, tx, list, cancellationToken).ConfigureAwait(false);
        }

        private void Seal(List<AuditEntry> list, Dictionary<string, string?> heads)
        {
            foreach (var entry in list)
            {
                var key = Key(Tenant(entry));
                heads[key] = AuditIntegrity.Seal(entry, heads[key], _signer);
            }
        }

        private void AcquireLock(IDbConnection conn, IDbTransaction tx, string? tenant)
        {
            var result = conn.ExecuteScalar<int>(AppLockSql, LockParameters(tenant), tx);
            EnsureLocked(result, tenant);
        }

        private async Task AcquireLockAsync(IDbConnection conn, IDbTransaction tx, string? tenant, CancellationToken cancellationToken)
        {
            var result = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                AppLockSql, LockParameters(tenant), tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            EnsureLocked(result, tenant);
        }

        private DynamicParameters LockParameters(string? tenant)
        {
            var p = new DynamicParameters();
            p.Add("Resource", GetLockResource(tenant), DbType.String, size: MaxResourceLength);
            p.Add("LockTimeout", _options.LockTimeoutMilliseconds, DbType.Int32);
            return p;
        }

        private static void EnsureLocked(int result, string? tenant)
        {
            // sp_getapplock: 0 = granted, 1 = granted after waiting, negative = timeout/cancel/deadlock/error.
            if (result < 0)
            {
                throw new TimeoutException(
                    "Unable to acquire the audit chain lock for " + (tenant == null ? "the default tenant" : "a tenant") +
                    " (sp_getapplock returned " + result.ToString(System.Globalization.CultureInfo.InvariantCulture) + ").");
            }
        }

        private static IEnumerable<string?> OrderedTenants(List<AuditEntry> list)
        {
            // Deterministic lock order prevents deadlocks between concurrent multi-tenant batches.
            return list.Select(Tenant).Distinct().OrderBy(t => t == null ? 0 : 1).ThenBy(t => t, StringComparer.Ordinal).ToList();
        }

        private static string? Tenant(AuditEntry entry) => entry.TenantId;

        // NULL and empty-string tenants are stored (and therefore chained) separately.
        private static string Key(string? tenant) => tenant == null ? "\u0000null" : "t:" + tenant;

        private static IDbTransaction RequireTransaction(IDbTransaction? transaction)
        {
            return transaction ?? throw new ArgumentNullException(nameof(transaction),
                "Chained writes on a caller-owned connection require an active transaction (sp_getapplock uses @LockOwner = 'Transaction').");
        }

        private static List<AuditEntry> Materialize(IEnumerable<AuditEntry> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            return entries.Where(e => e != null).ToList();
        }
    }
}
