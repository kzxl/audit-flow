# AuditFlow Architecture

`AuditFlow` separates zero-dependency change tracking from storage backends so domain libraries can depend solely on `AuditFlow` (`netstandard2.0`).

```mermaid
flowchart LR
    Entity["Tracked Entity"] --> CT["ChangeTracker (Compiled Expression Accessors)"]
    CT -->|"Before / After diff + [AuditMask]"| Pipe["ActorProvider + Enrichers + FieldRedactor"]
    Pipe --> Entry["AuditEntry + AuditPatchFormatter (RFC 6902)"]
    Entry --> Store{"IAuditStore / ITransactionalAuditStore"}
    Store --> Mem["InMemoryAuditStore"]
    Store --> Buf["BufferedAuditStore (Bounded + Drain)"]
    Store --> Comp["CompositeAuditStore (Fan-out)"]
    Store --> Sql["SqlServerAuditStore (SQL 2012+ Atomic TX)"]
```

## Key Design Invariants

- **Atomic writes**: `ITransactionalAuditStore` participates in the caller's `IDbConnection`/`IDbTransaction` without committing, rolling back, or disposing it.
- **No N+1 reads**: `SqlServerAuditStore` loads headers in one query and field details in a single batched `WHERE AuditLogId IN @Ids` query.
- **SQL Server 2012 compatibility**: Schema DDL uses `OBJECT_ID`/`COL_LENGTH`/`sys.indexes`; paging uses `OFFSET ... FETCH NEXT`; JSON storage parses client-side without `OPENJSON`.
- **Most-derived shadowing safety**: `AuditTypeMetadata` resolves property shadowing before applying `[AuditIgnore]` and scalar-type filtering.
- **Bounded shutdown drain**: `BufferedAuditStore` tracks in-flight writers, propagates a `DisposeTimeout` cancellation token to the background flush loop, and reports any unflushed batches via `OnFlushError`.
