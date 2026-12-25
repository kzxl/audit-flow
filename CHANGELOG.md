# Changelog

All notable changes to this project are documented in this file.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

## [2.1.0] - 2026-12-26

### Added

- Multi-target `AuditFlow` and `AuditFlow.SqlServer` to `netstandard2.0;net8.0;net9.0`.
- Support for `DateOnly`, `TimeOnly`, `Half`, `Int128`, and `UInt128` in `AuditTypeMetadata.IsSimpleType`.
- Explicit `ValueTask IAsyncDisposable.DisposeAsync()` on `BufferedAuditStore` (non-breaking alongside `public Task DisposeAsync()`).
- `AuditDiagnostics` (`ActivitySource` and `Meter` named `"AuditFlow"` on `net8.0+`).
- Tamper-evident hash chaining: `PrevHash`/`EntryHash`/`HashAlgorithm` on `AuditEntry`, `IAuditIntegritySigner`, `Sha256AuditIntegritySigner`, `HmacAuditIntegritySigner`, `AuditCanonicalizer`, `AuditChainVerifier`, `ChainedAuditStore`, and `SqlServerChainedAuditStore` (`sp_getapplock @LockOwner='Transaction'`).
- Batched `MERGE ... OUTPUT src.BatchIndex, INSERTED.Id` header inserts and chunked detail inserts in `SqlServerAuditStore.SaveBatchAsync`.
- `IAuditRetentionStore` (`PruneOlderThanAsync(DateTime cutoffUtc, int batchSize, CancellationToken)`) and keyset cursor paging (`AfterTimestampUtc`, `AfterId`) on `AuditQueryFilter`.
- `AuditFlow.EntityFrameworkCore` (`net8.0;net9.0`): two-phase `AuditSaveChangesInterceptor` sharing the ambient transaction.
- `AuditFlow.Extensions.DependencyInjection` (`net8.0;net9.0`): `AddAuditFlow()` fluent builder and hosted buffer drain service.

## [2.0.0] - 2026-12-25

### Breaking changes

- Renamed the library from `AuditTrail` to `AuditFlow`; namespaces are `AuditFlow` and `AuditFlow.SqlServer`.
- SQL Server support moved to the separate `AuditFlow.SqlServer` package; the core `AuditFlow` package has no dependencies.
- `AuditEntry` uses `ActorId`/`ActorName`/`TimestampUtc` instead of the 1.x user and timestamp fields.
- The legacy `AuditTrail` projects, solution, pack script and local package folder were removed.

### Added

- Attribute metadata: `[AuditTable]`, `[AuditColumn]`, `[AuditKey(order)]` with composite keys, `[AuditIgnore]`, `[AuditMask]`.
- Masking with `AuditMaskBehavior` and custom rendering through `IAuditFieldRedactor`.
- `IAuditActorProvider` and ordered `IAuditEnricher` pipeline in `AuditContext`.
- `ITransactionalAuditStore` for audit writes inside caller-owned connections and transactions.
- `AuditQueryFilter` / `PagedAuditResult<T>` and `IAuditStore.QueryAsync`.
- `BufferedAuditStore` (write-behind with backpressure and drain on dispose) and `CompositeAuditStore` (fan-out, best-effort mode).
- `AuditPatchFormatter`: RFC 6902 JSON Patch with RFC 6901 pointer escaping, and single-line summaries.
- Dependency-free netstandard2.0 JSON writer/reader for `ChangesJson`.
- `SqlServerAuditStore` constructor accepting `Func<DbConnection>`.
- `tests/AuditFlow.UnitTests` offline xUnit suite, including a fake ADO.NET provider for SQL store verification.
- CI workflow (`ci.yml`, Windows and Ubuntu) and release workflow (`release.yml`) packing both packages.

### Changed

- `SqlServerAuditStore.QueryAsync` returns the total with `COUNT(*) OVER()` in the page statement, so a page with details costs two round trips (header page + one batched detail query); a separate count runs only for pages beyond the last row.
- Reads select every header column (`TenantId`, `CorrelationId`, `AuditReason`, `MetadataJson`, `ChangesJson`, ...) and load details with one `WHERE AuditLogId IN (...)` query per up to 2000 entries.
- All generated SQL is SQL Server 2012 compatible (no `CREATE OR ALTER`, `DROP ... IF EXISTS`, `TRIM`, `STRING_AGG`, `OPENJSON`).
- Central package management through `Directory.Packages.props`.
