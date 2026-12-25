using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    public class PipelineTests
    {
        private sealed class OrderedEnricher : IAuditEnricher
        {
            private readonly string _tag;
            public int Calls;

            public OrderedEnricher(string tag) => _tag = tag;

            public void Enrich(AuditEntry entry)
            {
                Calls++;
                entry.MetadataJson = (entry.MetadataJson ?? string.Empty) + _tag;
            }
        }

        private sealed class PrefixRedactor : IAuditFieldRedactor
        {
            public readonly List<(string Name, bool Masked)> Calls = new List<(string, bool)>();

            public string? Redact(string propertyName, object? rawValue, bool isMasked)
            {
                Calls.Add((propertyName, isMasked));
                if (rawValue == null) return null;
                if (isMasked) return "len:" + rawValue.ToString()!.Length;
                if (propertyName == nameof(Profile.DisplayName)) return "R(" + rawValue.ToString()!.Length + ")";
                return AuditValueFormatter.Format(rawValue);
            }
        }

        [Fact]
        public void ActorProvider_FillsMissingFields_ContextOverridesProvider()
        {
            var store = new InMemoryAuditStore();
            var options = new AuditOptions { ActorProvider = new StaticAuditActorProvider("u1", "Alice", "t1", "c1") };
            using var audit = new AuditContext(store, options) { ActorName = "Override", AuditReason = "cleanup" };

            audit.TrackInsert(new Profile { Id = 1, DisplayName = "x" });
            audit.SaveChanges();

            var saved = Assert.Single(store.Entries);
            Assert.Equal("u1", saved.ActorId);
            Assert.Equal("Override", saved.ActorName);
            Assert.Equal("t1", saved.TenantId);
            Assert.Equal("c1", saved.CorrelationId);
            Assert.Equal("cleanup", saved.AuditReason);
        }

        [Fact]
        public void ActorProvider_NeverOverwritesExplicitEntryValues()
        {
            var store = new InMemoryAuditStore();
            var options = new AuditOptions { ActorProvider = new StaticAuditActorProvider("provider", tenantId: "provider-tenant") };
            using var audit = new AuditContext(store, options);

            var entry = Entries.Make(actor: "explicit", tenant: "explicit-tenant");
            audit.AddEntry(entry).SaveChanges();

            Assert.Equal("explicit", entry.ActorId);
            Assert.Equal("explicit-tenant", entry.TenantId);
        }

        [Fact]
        public void Enrichers_RunInRegistrationOrder_AfterActorApplied()
        {
            var store = new InMemoryAuditStore();
            var options = new AuditOptions { ActorProvider = new StaticAuditActorProvider("u1") };
            options.Enrichers.Add(new OrderedEnricher("A"));
            options.Enrichers.Add(new OrderedEnricher("B"));
            options.Enrichers.Add(new ActorEchoEnricher());
            using var audit = new AuditContext(store, options);

            audit.AddEntry(Entries.Make()).SaveChanges();

            Assert.Equal("AB|u1", store.Entries[0].MetadataJson);
        }

        private sealed class ActorEchoEnricher : IAuditEnricher
        {
            public void Enrich(AuditEntry entry) => entry.MetadataJson += "|" + entry.ActorId;
        }

        [Fact]
        public void Enrichers_RunOncePerEntry_WhenSaveIsRetriedAfterFailure()
        {
            var store = new RecordingStore { FailuresRemaining = 1 };
            var enricher = new OrderedEnricher("X");
            var options = new AuditOptions();
            options.Enrichers.Add(enricher);
            using var audit = new AuditContext(store, options);
            audit.AddEntry(Entries.Make());

            Assert.Throws<InvalidOperationException>(() => audit.SaveChanges());
            Assert.Equal(1, audit.PendingCount);
            Assert.Equal(1, audit.SaveChanges());

            Assert.Equal(1, enricher.Calls);
            Assert.Equal("X", store.Inner.Entries[0].MetadataJson);
            Assert.Equal(0, audit.PendingCount);
        }

        [Fact]
        public void FieldRedactor_IsInvokedForEveryRecordedValue_WithMaskFlag()
        {
            var redactor = new PrefixRedactor();
            var options = new AuditOptions { FieldRedactor = redactor };
            var original = new Profile { Id = 1, DisplayName = "Alpha", Secret = "abc", Score = 1m };
            var modified = original.Clone();
            modified.DisplayName = "Beta";
            modified.Secret = "abcdef";
            modified.Score = 2m;

            var changes = ChangeTracker.DetectChanges(original, modified, options)!.Changes.ToDictionary(c => c.FieldName);

            Assert.Equal("R(5)", changes["DisplayName"].OldValue);
            Assert.Equal("R(4)", changes["DisplayName"].NewValue);
            Assert.Equal("len:3", changes["Secret"].OldValue);
            Assert.Equal("len:6", changes["Secret"].NewValue);
            Assert.True(changes["Secret"].IsMasked);
            Assert.Equal("2", changes["Score"].NewValue);
            Assert.Contains(redactor.Calls, c => c.Name == "Secret" && c.Masked);
            Assert.Contains(redactor.Calls, c => c.Name == "DisplayName" && !c.Masked);
        }

        [Fact]
        public async Task Context_TrackedEntity_SavesUpdate_AndMovesBaseline()
        {
            var store = new InMemoryAuditStore();
            using var audit = new AuditContext(store);
            var profile = new Profile { Id = 7, DisplayName = "Alpha" };

            audit.Track(profile);
            Assert.Equal(0, await audit.SaveChangesAsync());

            profile.DisplayName = "Beta";
            Assert.Equal(1, await audit.SaveChangesAsync());
            Assert.Equal(0, await audit.SaveChangesAsync());

            var history = await audit.GetHistoryAsync("Profiles", "7");
            var change = Assert.Single(Assert.Single(history).Changes);
            Assert.Equal("Beta", change.NewValue);
        }

        [Fact]
        public void Context_TransactionalSave_RequiresTransactionalStore_AndNeverTouchesConnection()
        {
            var db = new FakeDatabase();
            using var conn = db.CreateConnection();
            conn.Open();
            using var tx = conn.BeginTransaction();

            var store = new InMemoryAuditStore();
            using (var audit = new AuditContext(store))
            {
                audit.TrackInsert(new Profile { Id = 1 });
                Assert.Equal(1, audit.SaveChanges(conn, tx));
            }
            Assert.Equal(1, store.Count);
            Assert.False(conn.IsDisposed);
            Assert.False(((FakeTransaction)tx).IsDisposed);
            Assert.Empty(db.Commands);

            using var nonTransactional = new AuditContext(new CompositeAuditStore(new InMemoryAuditStore()));
            nonTransactional.TrackInsert(new Profile { Id = 2 });
            Assert.Throws<InvalidOperationException>(() => nonTransactional.SaveChanges(conn, tx));
        }

        [Fact]
        public void Context_Dispose_PreventsFurtherUse()
        {
            var audit = new AuditContext(new InMemoryAuditStore());
            audit.Track(new Profile { Id = 1 });
            audit.Dispose();

            Assert.Equal(0, audit.TrackedCount);
            Assert.Throws<ObjectDisposedException>(() => audit.Track(new Profile { Id = 2 }));
        }
    }
}
