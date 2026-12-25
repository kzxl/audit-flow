using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace AuditFlow.UnitTests.Infrastructure
{
    public enum RecordStatus
    {
        Draft = 0,
        Active = 1,
        Archived = 2
    }

    [AuditTable("Profiles")]
    public class Profile
    {
        public int Id { get; set; }
        public string? DisplayName { get; set; }
        public decimal Score { get; set; }

        [AuditColumn("display_code")]
        public string? Code { get; set; }

        [AuditIgnore]
        public string? InternalNote { get; set; }

        [AuditMask]
        public string? Secret { get; set; }

        [AuditMask("[hidden]")]
        public string? Token { get; set; }

        public Profile Clone() => (Profile)MemberwiseClone();
    }

    public class TypeMatrix
    {
        public int Id { get; set; }
        public long LongValue { get; set; }
        public bool Flag { get; set; }
        public double Ratio { get; set; }
        public decimal Amount { get; set; }
        public Guid Uid { get; set; }
        public DateTime When { get; set; }
        public DateTimeOffset WhenOffset { get; set; }
        public RecordStatus Status { get; set; }
        public byte[]? Payload { get; set; }
        public int? OptionalNumber { get; set; }
        public DateTime? OptionalDate { get; set; }
        public TimeSpan Duration { get; set; }
        public string? Text { get; set; }

        public TypeMatrix Clone()
        {
            var copy = (TypeMatrix)MemberwiseClone();
            copy.Payload = Payload == null ? null : (byte[])Payload.Clone();
            return copy;
        }
    }

    public class CompositeRecord
    {
        [AuditKey(1)]
        public int Sequence { get; set; }

        [AuditKey(0)]
        public string? Region { get; set; }

        public int Quantity { get; set; }
    }

    public class NoKeyRecord
    {
        public string? Label { get; set; }
    }

    /// <summary>Store that fails every write; reads return empty results.</summary>
    public sealed class ThrowingStore : IAuditStore
    {
        public int Attempts;

        public void EnsureCreated() => Fail();
        public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) { Fail(); return Task.CompletedTask; }
        public void Save(AuditEntry entry) => Fail();
        public Task SaveAsync(AuditEntry entry, CancellationToken cancellationToken = default) { Fail(); return Task.CompletedTask; }
        public void SaveBatch(IEnumerable<AuditEntry> entries) => Fail();
        public Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default) { Fail(); return Task.CompletedTask; }
        public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey) => Array.Empty<AuditEntry>();
        public Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AuditEntry>>(Array.Empty<AuditEntry>());
        public IReadOnlyList<AuditEntry> GetTableHistory(string tableName, int top = 100) => Array.Empty<AuditEntry>();
        public Task<IReadOnlyList<AuditEntry>> GetTableHistoryAsync(string tableName, int top = 100, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AuditEntry>>(Array.Empty<AuditEntry>());
        public Task<PagedAuditResult<AuditEntry>> QueryAsync(AuditQueryFilter filter, CancellationToken cancellationToken = default)
            => Task.FromResult(new PagedAuditResult<AuditEntry>(Array.Empty<AuditEntry>(), 0, 1, 1));

        private void Fail()
        {
            Interlocked.Increment(ref Attempts);
            throw new InvalidOperationException("Store unavailable.");
        }
    }

    /// <summary>Records batch sizes and optionally fails the first N batch writes.</summary>
    public sealed class RecordingStore : IAuditStore
    {
        private readonly object _sync = new object();
        public InMemoryAuditStore Inner { get; } = new InMemoryAuditStore();
        public List<int> BatchSizes { get; } = new List<int>();
        public int FailuresRemaining { get; set; }

        public void EnsureCreated() { }
        public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Save(AuditEntry entry) => SaveBatch(new[] { entry });
        public Task SaveAsync(AuditEntry entry, CancellationToken cancellationToken = default) => SaveBatchAsync(new[] { entry }, cancellationToken);

        public void SaveBatch(IEnumerable<AuditEntry> entries)
        {
            var list = new List<AuditEntry>(entries);
            lock (_sync)
            {
                if (FailuresRemaining > 0)
                {
                    FailuresRemaining--;
                    throw new InvalidOperationException("Transient failure.");
                }
                BatchSizes.Add(list.Count);
            }
            Inner.SaveBatch(list);
        }

        public Task SaveBatchAsync(IEnumerable<AuditEntry> entries, CancellationToken cancellationToken = default)
        {
            SaveBatch(entries);
            return Task.CompletedTask;
        }

        public IReadOnlyList<AuditEntry> GetHistory(string tableName, string primaryKey) => Inner.GetHistory(tableName, primaryKey);
        public Task<IReadOnlyList<AuditEntry>> GetHistoryAsync(string tableName, string primaryKey, CancellationToken cancellationToken = default)
            => Inner.GetHistoryAsync(tableName, primaryKey, cancellationToken);
        public IReadOnlyList<AuditEntry> GetTableHistory(string tableName, int top = 100) => Inner.GetTableHistory(tableName, top);
        public Task<IReadOnlyList<AuditEntry>> GetTableHistoryAsync(string tableName, int top = 100, CancellationToken cancellationToken = default)
            => Inner.GetTableHistoryAsync(tableName, top, cancellationToken);
        public Task<PagedAuditResult<AuditEntry>> QueryAsync(AuditQueryFilter filter, CancellationToken cancellationToken = default)
            => Inner.QueryAsync(filter, cancellationToken);
    }

    internal static class Entries
    {
        public static AuditEntry Make(
            string table = "Profiles",
            string pk = "1",
            AuditAction action = AuditAction.Update,
            DateTime? timestampUtc = null,
            string? tenant = null,
            string? actor = null,
            string? correlation = null)
        {
            return new AuditEntry
            {
                TableName = table,
                PrimaryKey = pk,
                Action = action,
                TimestampUtc = timestampUtc ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                TenantId = tenant,
                ActorId = actor,
                CorrelationId = correlation,
                Changes = new List<FieldChange> { new FieldChange("DisplayName", "a", "b") }
            };
        }
    }
}
