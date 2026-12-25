using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AuditFlow.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AuditFlow.UnitTests
{
    public sealed class EfCoreAndDiTests
    {
        [Fact]
        public async Task Interceptor_CapturesAddedModifiedDeleted_AndMasksNonPublicOrConvertedProperties()
        {
            var store = new InMemoryAuditStore();
            var options = new AuditOptions { DefaultMaskValue = "***" };
            var interceptor = new AuditSaveChangesInterceptor(store, options);

            var dbOptions = new DbContextOptionsBuilder<SampleDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                .AddInterceptors(interceptor)
                .Options;

            int id;
            using (var db = new SampleDbContext(dbOptions))
            {
                var item = new SampleItem { Name = "Alpha", SecretUri = new Uri("https://example.com/token") };
                item.SetInternalSecret("top-secret-42");
                db.Items.Add(item);
                db.Entry(item).Property("ShadowTag").CurrentValue = "tag-v1";
                await db.SaveChangesAsync();
                id = item.Id;
            }

            using (var db = new SampleDbContext(dbOptions))
            {
                var item = await db.Items.SingleAsync(x => x.Id == id);
                item.Name = "Beta";
                item.SetInternalSecret("rotated-99");
                await db.SaveChangesAsync();
            }

            using (var db = new SampleDbContext(dbOptions))
            {
                var item = await db.Items.SingleAsync(x => x.Id == id);
                db.Items.Remove(item);
                await db.SaveChangesAsync();
            }

            var all = await store.QueryAsync(new AuditQueryFilter { PageSize = 50 });
            Assert.Equal(3, all.TotalCount);

            var insert = all.Items.Single(e => e.Action == AuditAction.Insert);
            Assert.Equal(id.ToString(), insert.PrimaryKey);
            Assert.Contains(insert.Changes, c => c.FieldName == "ShadowTag" && c.NewValue == "tag-v1");
            Assert.Equal("***", insert.Changes.Single(c => c.FieldName == "SecretUri").NewValue);
            Assert.Equal("***", insert.Changes.Single(c => c.FieldName == "InternalSecret").NewValue);

            var update = all.Items.Single(e => e.Action == AuditAction.Update);
            Assert.Equal("Alpha", update.Changes.Single(c => c.FieldName == "Name").OldValue);
            Assert.Equal("Beta", update.Changes.Single(c => c.FieldName == "Name").NewValue);
            Assert.Equal("***", update.Changes.Single(c => c.FieldName == "InternalSecret").NewValue);
            Assert.DoesNotContain("top-secret", update.Changes.Single(c => c.FieldName == "InternalSecret").OldValue ?? string.Empty);

            Assert.Single(all.Items, e => e.Action == AuditAction.Delete);
        }

        [Fact]
        public async Task AddAuditFlow_RegistersBufferedPipelineAndDrainsOnStopAsync()
        {
            var inner = new InMemoryAuditStore();
            var services = new ServiceCollection();
            services.AddAuditFlow(b => b
                .UseStore(_ => inner)
                .UseIntegrityChain(new Sha256AuditIntegritySigner())
                .UseBuffering(o =>
                {
                    o.BatchSize = 50;
                    o.FlushInterval = TimeSpan.FromMinutes(5);
                }));

            using var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
            {
                var ctx = scope.ServiceProvider.GetRequiredService<AuditContext>();
                var item = new SampleItem { Id = 1, Name = "Initial" };
                ctx.Track(item);
                item.Name = "Updated";
                await ctx.SaveChangesAsync();
            }

            var hosted = provider.GetServices<IHostedService>().ToList();
            Assert.NotEmpty(hosted);
            foreach (var h in hosted)
            {
                await h.StartAsync(CancellationToken.None);
                await h.StopAsync(CancellationToken.None);
            }

            var saved = await inner.QueryAsync(new AuditQueryFilter { PageSize = 10 });
            Assert.Equal(1, saved.TotalCount);
            Assert.NotNull(saved.Items[0].EntryHash);
        }

        [Fact]
        public async Task ChainedAuditStore_ResolvesNullTenantHeadAcrossPages()
        {
            var inner = new InMemoryAuditStore();
            var signer = new Sha256AuditIntegritySigner();
            var store1 = new ChainedAuditStore(inner, signer);

            var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var genesis = new AuditEntry { TableName = "Items", PrimaryKey = "1", Action = AuditAction.Insert, TimestampUtc = baseTime, TenantId = null };
            await store1.SaveAsync(genesis);
            Assert.NotNull(genesis.EntryHash);

            // Push >500 newer entries for another tenant so the null-tenant genesis falls off page 1.
            var otherBatch = Enumerable.Range(1, 520).Select(i => new AuditEntry
            {
                TableName = "Items",
                PrimaryKey = "o" + i,
                Action = AuditAction.Insert,
                TimestampUtc = baseTime.AddMinutes(i),
                TenantId = "tenant-other"
            }).ToList();
            await inner.SaveBatchAsync(otherBatch);

            // New ChainedAuditStore instance (cold cache) must still find null-tenant genesis across page 2.
            var store2 = new ChainedAuditStore(inner, signer);
            var next = new AuditEntry { TableName = "Items", PrimaryKey = "2", Action = AuditAction.Insert, TimestampUtc = baseTime.AddHours(20), TenantId = null };
            await store2.SaveAsync(next);

            Assert.Equal(genesis.EntryHash, next.PrevHash);
        }

        private sealed class SampleDbContext : DbContext
        {
            public SampleDbContext(DbContextOptions<SampleDbContext> options) : base(options) { }
            public DbSet<SampleItem> Items => Set<SampleItem>();

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                modelBuilder.Entity<SampleItem>(e =>
                {
                    e.HasKey(x => x.Id);
                    e.Property(x => x.SecretUri).HasConversion(
                        u => u == null ? null : u.ToString(),
                        s => s == null ? null : new Uri(s));
                    e.Property<string>("InternalSecret");
                    e.Property<string?>("ShadowTag");
                });
            }
        }

        [AuditTable("SampleItems")]
        private sealed class SampleItem
        {
            [AuditKey]
            public int Id { get; set; }
            public string Name { get; set; } = string.Empty;

            [AuditMask]
            public Uri? SecretUri { get; set; }

            [AuditMask]
            private string InternalSecret { get; set; } = string.Empty;

            public void SetInternalSecret(string value) => InternalSecret = value;
        }
    }
}
