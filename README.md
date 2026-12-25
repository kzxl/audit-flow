# AuditFlow

> Dependency-free change tracking and audit logging for .NET — who changed what, when, and from which value to which value.

[![CI](https://github.com/kzxl/audit-flow/actions/workflows/ci.yml/badge.svg)](https://github.com/kzxl/audit-flow/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/AuditFlow.svg?label=AuditFlow)](https://www.nuget.org/packages/AuditFlow)
[![NuGet](https://img.shields.io/nuget/v/AuditFlow.SqlServer.svg?label=AuditFlow.SqlServer)](https://www.nuget.org/packages/AuditFlow.SqlServer)
[![.NET Standard](https://img.shields.io/badge/.NET%20Standard-2.0-blue)](https://learn.microsoft.com/dotnet/standard/net-standard)
[![SQL Server](https://img.shields.io/badge/SQL%20Server-2012%2B-red)](#sql-server-2012-compatibility)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**Version 2.0.0** — successor of `AuditTrail` 1.x. See [CHANGELOG.md](CHANGELOG.md) for breaking changes.

## Packages

| Package | Target | Dependencies | Purpose |
|---------|--------|--------------|---------|
| `AuditFlow` | netstandard2.0 | none | Change detection, metadata, pipeline, JSON Patch, in-memory/buffered/composite stores |
| `AuditFlow.SqlServer` | netstandard2.0, net9.0 | Dapper, Microsoft.Data.SqlClient | `SqlServerAuditStore` (transactional, SQL Server 2012+) |

```bash
dotnet add package AuditFlow
dotnet add package AuditFlow.SqlServer
```

## Features

| Feature | Description |
|---------|-------------|
| Compiled accessors | Expression-compiled getters and typed equality; no reflection after first use of a type |
| Fast equality | Typed comparison for primitives, `decimal` (scale-insensitive), `Guid`, `DateTime`, `DateTimeOffset`, enums, nullables and `byte[]` (by content) |
| Attribute metadata | `[AuditTable]`, `[AuditColumn]`, `[AuditKey(order)]` (composite keys), `[AuditIgnore]`, `[AuditMask]` |
| Masking and redaction | Masked fields are compared on raw values but recorded masked; `IAuditFieldRedactor` for custom rendering |
| Pipeline | `IAuditActorProvider` (actor, tenant, correlation) and ordered `IAuditEnricher` instances |
| JSON | Pure netstandard2.0 JSON writer/reader for `ChangesJson`; RFC 6902 JSON Patch with RFC 6901 pointer escaping |
| Stores | `InMemoryAuditStore`, `BufferedAuditStore` (write-behind, backpressure), `CompositeAuditStore` (fan-out, best-effort), `SqlServerAuditStore` |
| Transactions | `ITransactionalAuditStore` writes inside the caller's connection and transaction; never commits, rolls back or disposes them |
| Querying | `QueryAsync` with tenant, table, key, actor, action, date range and correlation filters plus paging metadata |

## Quick start

```csharp
using AuditFlow;
using AuditFlow.SqlServer;

[AuditTable("Profiles")]
public class Profile
{
    public int Id { get; set; }                  // key by convention
    public string? DisplayName { get; set; }
    [AuditColumn("display_code")] public string? Code { get; set; }
    [AuditMask] public string? ApiToken { get; set; }
    [AuditIgnore] public string? CachedValue { get; set; }
}

var options = new AuditOptions
{
    StorageMode = AuditStorageMode.NormalizedTables, // or SingleTableJson, Both
    ActorProvider = new StaticAuditActorProvider("u-17", "Alice", tenantId: "tenant-a")
};

var store = new SqlServerAuditStore(connectionString, options);
await store.EnsureCreatedAsync();

using var audit = new AuditContext(store, options) { AuditReason = "Profile edit" };

audit.Track(profile);              // capture baseline
profile.DisplayName = "New name";  // mutate
await audit.SaveChangesAsync();    // detects and stores the update
```

Stateless detection without a context:

```csharp
AuditEntry? entry = ChangeTracker.DetectChanges(original, modified, options);
string patch   = AuditPatchFormatter.ToJsonPatch(entry!);  // [{"op":"replace","path":"/DisplayName","value":"New name"}]
string summary = AuditPatchFormatter.ToSummary(entry!);    // Update Profiles[42]: DisplayName 'Old' -> 'New name'
```

## Transactional audit (atomic with the business change)

```csharp
await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync();
await using var transaction = connection.BeginTransaction();

// ... business writes using the same connection and transaction ...

using var audit = new AuditContext(store, options);
audit.TrackUpdate(original, modified);
await audit.SaveChangesAsync(connection, transaction); // audit rows join the caller's transaction

await transaction.CommitAsync(); // audit rows commit or roll back together with the business change
```

The store never commits, rolls back or disposes the caller's transaction, and never disposes the caller's connection.
A closed connection is opened for the call and closed again before returning.

## Querying

```csharp
var page = await store.QueryAsync(new AuditQueryFilter
{
    TenantId = "tenant-a",
    TableName = "Profiles",
    FromUtc = DateTime.UtcNow.AddDays(-7),
    Page = 1,
    PageSize = 50
});

Console.WriteLine($"{page.TotalCount} entries, {page.TotalPages} pages, more: {page.HasMore}");
```

`SqlServerAuditStore` reads never issue one query per entry: headers are loaded with one statement (paged queries
compute the total with `COUNT(*) OVER()`), and details for the whole page are loaded with one batched
`WHERE AuditLogId IN (...)` query. In `SingleTableJson` mode `ChangesJson` is parsed client-side.

## Buffered and composite stores

```csharp
var buffered = new BufferedAuditStore(store, new BufferedAuditStoreOptions
{
    BatchSize = 200,
    MaxQueueCapacity = 10_000,
    OverflowMode = BufferedAuditOverflowMode.Wait // or DropNewest, Throw
});
await buffered.DisposeAsync(); // drains pending entries

var composite = new CompositeAuditStore(new IAuditStore[] { store, new InMemoryAuditStore() }, bestEffort: true);
```

## SQL Server 2012 compatibility

All DDL and DML emitted by `SqlServerAuditStore` runs on SQL Server 2012 and later:

- Existence checks use `SCHEMA_ID`, `OBJECT_ID`, `COL_LENGTH` and `sys.indexes`.
- No `CREATE OR ALTER`, `DROP ... IF EXISTS`, `TRIM()`, `STRING_AGG()`, `OPENJSON()` or other JSON functions.
- Paging uses `OFFSET ... FETCH` (SQL Server 2012+).
- `EnsureCreated` is idempotent and adds missing columns to tables created by earlier versions.

## Schema

```
AuditLog                              AuditLogDetail
├── Id            BIGINT IDENTITY PK  ├── Id          BIGINT IDENTITY PK
├── TableName     NVARCHAR(128)       ├── AuditLogId  BIGINT FK -> AuditLog (ON DELETE CASCADE)
├── EntityType    NVARCHAR(512)       ├── FieldName   NVARCHAR(256)
├── PrimaryKey    NVARCHAR(256)       ├── OldValue    NVARCHAR(MAX)
├── Action        INT (1/2/3)         ├── NewValue    NVARCHAR(MAX)
├── ActorId       NVARCHAR(256)       └── IsMasked    BIT
├── ActorName     NVARCHAR(256)
├── TenantId      NVARCHAR(128)
├── CorrelationId NVARCHAR(128)
├── AuditReason   NVARCHAR(1000)
├── MetadataJson  NVARCHAR(MAX)
├── TimestampUtc  DATETIME2(7)
└── ChangesJson   NVARCHAR(MAX)
```

Schema, table prefix and table names are configurable through `AuditOptions`.

## Building and testing

```bash
dotnet test AuditFlow.slnx -c Release --nologo
```

The unit tests run fully offline; `SqlServerAuditStore` is verified through an in-process fake ADO.NET provider.

## License

MIT — see [LICENSE](LICENSE).
