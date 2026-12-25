using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    public class IntegrityChainTests
    {
        private static readonly byte[] Key = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");

        private static AuditEntry Sample(string? tenant = "t1", string pk = "1") => new AuditEntry
        {
            TableName = "Profiles",
            EntityType = "Sample.Profile",
            PrimaryKey = pk,
            Action = AuditAction.Update,
            ActorId = "u1",
            TenantId = tenant,
            MetadataJson = "{\"a\":1}",
            TimestampUtc = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc).AddTicks(1234567),
            Changes = new List<FieldChange>
            {
                new FieldChange("Score", "1.5", "2.5"),
                new FieldChange("Name", "a", "b"),
                new FieldChange("Secret", "***", "***", true)
            }
        };

        private static List<AuditEntry> ChainOf(InMemoryAuditStore store, string? tenant)
        {
            return store.Entries.Where(e => e.TenantId == tenant).OrderBy(e => e.Id).ToList();
        }

        // ─── Canonicalizer ────────────────────────────────────────

        [Fact]
        public void Canonicalize_DistinguishesNullFromEmpty()
        {
            var withNull = Sample();
            withNull.AuditReason = null;
            var withEmpty = Sample();
            withEmpty.AuditReason = string.Empty;

            Assert.NotEqual(AuditCanonicalizer.Canonicalize(withNull), AuditCanonicalizer.Canonicalize(withEmpty));
            Assert.Contains("\nAuditReason=~", AuditCanonicalizer.Canonicalize(withNull));
            Assert.Contains("\nAuditReason=0:", AuditCanonicalizer.Canonicalize(withEmpty));
        }

        [Fact]
        public void Canonicalize_IsIndependentOfChangeOrder_AndCulture()
        {
            var a = Sample();
            var b = Sample();
            b.Changes = b.Changes.Reverse().ToList();

            var original = CultureInfo.CurrentCulture;
            string canonicalA;
            string canonicalB;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
                canonicalA = AuditCanonicalizer.Canonicalize(a);
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                canonicalB = AuditCanonicalizer.Canonicalize(b);
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }

            Assert.Equal(canonicalA, canonicalB);
            Assert.StartsWith(AuditCanonicalizer.FormatVersion, canonicalA);
            Assert.Contains("\nTimestampUtcTicks=" + a.TimestampUtc.Ticks.ToString(CultureInfo.InvariantCulture).Length + ":" + a.TimestampUtc.Ticks.ToString(CultureInfo.InvariantCulture), canonicalA);
            Assert.True(canonicalA.IndexOf("Field=4:Name", StringComparison.Ordinal) < canonicalA.IndexOf("Field=5:Score", StringComparison.Ordinal));
        }

        [Fact]
        public void Canonicalize_UsesUtcTicks_ForLocalAndUtcTimestamps()
        {
            var utc = Sample();
            var local = Sample();
            local.TimestampUtc = utc.TimestampUtc.ToLocalTime();

            Assert.Equal(AuditCanonicalizer.Canonicalize(utc), AuditCanonicalizer.Canonicalize(local));
        }

        [Fact]
        public void Canonicalize_LengthPrefix_PreventsSeparatorCollisions()
        {
            var a = Sample();
            a.ActorId = "x\nActorName=1:y";
            a.ActorName = null;
            var b = Sample();
            b.ActorId = "x";
            b.ActorName = "y";

            Assert.NotEqual(AuditCanonicalizer.Canonicalize(a), AuditCanonicalizer.Canonicalize(b));
        }

        [Fact]
        public void Canonicalize_IncludesPrevHashAndAlgorithm_ButNotIdOrEntryHash()
        {
            var a = Sample();
            var b = Sample();
            b.Id = 99;
            b.EntryHash = "ffff";
            Assert.Equal(AuditCanonicalizer.Canonicalize(a), AuditCanonicalizer.Canonicalize(b));

            b.PrevHash = "abcd";
            Assert.NotEqual(AuditCanonicalizer.Canonicalize(a), AuditCanonicalizer.Canonicalize(b));
            b.PrevHash = null;
            b.HashAlgorithm = "SHA256";
            Assert.NotEqual(AuditCanonicalizer.Canonicalize(a), AuditCanonicalizer.Canonicalize(b));
        }

        // ─── Signers ──────────────────────────────────────────────

        [Fact]
        public void Sha256Signer_MatchesKnownVector()
        {
            Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Sha256AuditIntegritySigner.Instance.ComputeHash("abc"));
            Assert.Equal("SHA256", Sha256AuditIntegritySigner.Instance.Algorithm);
        }

        [Fact]
        public void HmacSigner_IsKeyed_Deterministic_AndValidatesKey()
        {
            var signer = new HmacAuditIntegritySigner(Key, "k1");
            var other = new HmacAuditIntegritySigner(Encoding.UTF8.GetBytes("fedcba9876543210fedcba9876543210"));

            Assert.Equal("HMACSHA256:k1", signer.Algorithm);
            Assert.Equal("HMACSHA256", other.Algorithm);
            Assert.Equal(signer.ComputeHash("payload"), signer.ComputeHash("payload"));
            Assert.NotEqual(signer.ComputeHash("payload"), other.ComputeHash("payload"));
            Assert.NotEqual(signer.ComputeHash("payload"), Sha256AuditIntegritySigner.Instance.ComputeHash("payload"));
            Assert.Equal(64, signer.ComputeHash("payload").Length);

            Assert.Throws<ArgumentException>(() => new HmacAuditIntegritySigner(new byte[8]));
            Assert.Throws<ArgumentException>(() => new HmacAuditIntegritySigner(Key, "a:b"));
            Assert.Throws<ArgumentNullException>(() => new HmacAuditIntegritySigner(null!));
        }

        [Fact]
        public void HmacSigner_CopiesKey()
        {
            var key = (byte[])Key.Clone();
            var signer = new HmacAuditIntegritySigner(key);
            var before = signer.ComputeHash("x");
            key[0] ^= 0xFF;
            Assert.Equal(before, signer.ComputeHash("x"));
        }

        // ─── Verifier ─────────────────────────────────────────────

        [Fact]
        public void Seal_ThenVerify_DetectsContentChange()
        {
            var signer = new HmacAuditIntegritySigner(Key);
            var entries = Enumerable.Range(1, 4).Select(i => Sample(pk: i.ToString())).ToList();
            string? previous = null;
            foreach (var entry in entries) previous = AuditIntegrity.Seal(entry, previous, signer);

            Assert.Null(entries[0].PrevHash);
            Assert.Equal(entries[0].EntryHash, entries[1].PrevHash);
            Assert.True(AuditChainVerifier.Verify(entries, signer).IsValid);
            Assert.Equal(4, AuditChainVerifier.Verify(entries, signer).VerifiedCount);

            entries[2].Changes[0].NewValue = "tampered";
            var result = AuditChainVerifier.Verify(entries, signer);
            Assert.False(result.IsValid);
            Assert.Equal(2, result.FailedIndex);
            Assert.Equal(2, result.VerifiedCount);
            Assert.Contains("modified", result.FailureReason);
        }

        [Fact]
        public void Verify_DetectsRemovedReorderedAndForeignEntries()
        {
            var signer = Sha256AuditIntegritySigner.Instance;
            var entries = Enumerable.Range(1, 4).Select(i => Sample(pk: i.ToString())).ToList();
            string? previous = null;
            foreach (var entry in entries) previous = AuditIntegrity.Seal(entry, previous, signer);

            var removed = new List<AuditEntry> { entries[0], entries[2], entries[3] };
            var broken = AuditChainVerifier.Verify(removed, signer);
            Assert.False(broken.IsValid);
            Assert.Equal(1, broken.FailedIndex);
            Assert.Contains("link", broken.FailureReason);

            var reordered = new List<AuditEntry> { entries[0], entries[2], entries[1], entries[3] };
            Assert.False(AuditChainVerifier.Verify(reordered, signer).IsValid);

            var wrongAlgorithm = AuditChainVerifier.Verify(entries, new HmacAuditIntegritySigner(Key));
            Assert.False(wrongAlgorithm.IsValid);
            Assert.Contains("Algorithm mismatch", wrongAlgorithm.FailureReason);

            var unsealed = new List<AuditEntry> { Sample() };
            unsealed[0].HashAlgorithm = signer.Algorithm;
            Assert.Contains("missing", AuditChainVerifier.Verify(unsealed, signer).FailureReason);

            Assert.True(AuditChainVerifier.Verify(Array.Empty<AuditEntry>(), signer).IsValid);
        }

        [Fact]
        public void Verify_WithAnchor_RequiresGenesisOrExpectedPredecessor()
        {
            var signer = Sha256AuditIntegritySigner.Instance;
            var entries = Enumerable.Range(1, 3).Select(i => Sample(pk: i.ToString())).ToList();
            string? previous = null;
            foreach (var entry in entries) previous = AuditIntegrity.Seal(entry, previous, signer);

            Assert.True(AuditChainVerifier.Verify(entries, signer, null).IsValid);

            var segment = entries.Skip(1).ToList();
            Assert.True(AuditChainVerifier.Verify(segment, signer).IsValid); // anchor accepted
            Assert.False(AuditChainVerifier.Verify(segment, signer, null).IsValid); // not a genesis segment
            Assert.True(AuditChainVerifier.Verify(segment, signer, entries[0].EntryHash).IsValid);
        }

        // ─── ChainedAuditStore ────────────────────────────────────

        [Fact]
        public async Task ChainedStore_ChainsPerTenant_AndProducesVerifiableChains()
        {
            var inner = new InMemoryAuditStore();
            var signer = new HmacAuditIntegritySigner(Key);
            var store = new ChainedAuditStore(inner, signer);

            await store.SaveBatchAsync(new[] { Sample("a", "1"), Sample("b", "1"), Sample("a", "2") });
            await store.SaveAsync(Sample("a", "3"));
            store.Save(Sample(null, "4"));
            store.SaveBatch(new[] { Sample(null, "5"), Sample("b", "2") });

            var chainA = ChainOf(inner, "a");
            var chainB = ChainOf(inner, "b");
            var chainNull = ChainOf(inner, null);
            Assert.Equal(3, chainA.Count);
            Assert.Null(chainA[0].PrevHash);
            Assert.Null(chainB[0].PrevHash);
            Assert.Null(chainNull[0].PrevHash);
            Assert.All(inner.Entries, e => Assert.Equal(signer.Algorithm, e.HashAlgorithm));

            Assert.True(AuditChainVerifier.Verify(chainA, signer, null).IsValid);
            Assert.True(AuditChainVerifier.Verify(chainB, signer, null).IsValid);
            Assert.True(AuditChainVerifier.Verify(chainNull, signer, null).IsValid);
        }

        [Fact]
        public async Task ChainedStore_NewInstance_ResumesChainFromInnerStore()
        {
            var inner = new InMemoryAuditStore();
            var signer = Sha256AuditIntegritySigner.Instance;

            await new ChainedAuditStore(inner, signer).SaveBatchAsync(new[] { Sample("a", "1"), Sample("a", "2") });
            await new ChainedAuditStore(inner, signer).SaveAsync(Sample("a", "3")); // simulates a process restart

            var chain = ChainOf(inner, "a");
            Assert.Equal(chain[1].EntryHash, chain[2].PrevHash);
            Assert.True(AuditChainVerifier.Verify(chain, signer, null).IsValid);
        }

        [Fact]
        public async Task ChainedStore_ConcurrentWriters_ProduceSingleLinearChain()
        {
            var inner = new InMemoryAuditStore();
            var signer = Sha256AuditIntegritySigner.Instance;
            var store = new ChainedAuditStore(inner, signer);

            await Task.WhenAll(Enumerable.Range(0, 64).Select(i => Task.Run(() => store.SaveAsync(Sample("hot", i.ToString())))));

            var chain = ChainOf(inner, "hot");
            Assert.Equal(64, chain.Count);
            Assert.Single(chain, e => e.PrevHash == null);
            Assert.True(AuditChainVerifier.Verify(chain, signer, null).IsValid);
        }

        [Fact]
        public async Task ChainedStore_FailedWrite_ReResolvesHead_AndKeepsChainValid()
        {
            var inner = new RecordingStore { FailuresRemaining = 0 };
            var signer = Sha256AuditIntegritySigner.Instance;
            var store = new ChainedAuditStore(inner, signer);

            await store.SaveAsync(Sample("a", "1"));
            inner.FailuresRemaining = 1;
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(Sample("a", "2")));
            await store.SaveAsync(Sample("a", "3"));

            var chain = ChainOf(inner.Inner, "a");
            Assert.Equal(new[] { "1", "3" }, chain.Select(e => e.PrimaryKey));
            Assert.True(AuditChainVerifier.Verify(chain, signer, null).IsValid);
        }

        [Fact]
        public async Task ChainedStore_UsesCustomStreamKeyAndHeadResolver()
        {
            var inner = new InMemoryAuditStore();
            var signer = Sha256AuditIntegritySigner.Instance;
            var resolved = new List<string>();
            var store = new ChainedAuditStore(inner, signer, new ChainedAuditStoreOptions
            {
                StreamKeySelector = e => e.TableName,
                HeadResolver = (key, ct) =>
                {
                    lock (resolved) resolved.Add(key);
                    return Task.FromResult<string?>(key == "Profiles" ? "anchor" : null);
                }
            });

            await store.SaveBatchAsync(new[] { Sample("a", "1"), Sample("b", "2") });
            await store.SaveAsync(Sample("c", "3"));

            Assert.Equal(new[] { "Profiles" }, resolved); // resolved once, then cached
            var chain = inner.Entries.OrderBy(e => e.Id).ToList();
            Assert.Equal("anchor", chain[0].PrevHash);
            Assert.True(AuditChainVerifier.Verify(chain, signer, "anchor").IsValid);
        }

        [Fact]
        public void ChainedStore_DelegatesReads_AndValidatesArguments()
        {
            var inner = new InMemoryAuditStore();
            var store = new ChainedAuditStore(inner, Sha256AuditIntegritySigner.Instance);
            store.Save(Sample("a", "1"));

            Assert.Single(store.GetHistory("Profiles", "1"));
            Assert.Single(store.GetTableHistory("Profiles"));
            Assert.Same(inner, store.Inner);
            Assert.Throws<ArgumentNullException>(() => new ChainedAuditStore(null!, Sha256AuditIntegritySigner.Instance));
            Assert.Throws<ArgumentNullException>(() => new ChainedAuditStore(inner, null!));
            Assert.Throws<ArgumentNullException>(() => store.Save(null!));
        }

        [Fact]
        public async Task ChainedStore_ResetHeads_ForcesResolution()
        {
            int calls = 0;
            var store = new ChainedAuditStore(new InMemoryAuditStore(), Sha256AuditIntegritySigner.Instance, new ChainedAuditStoreOptions
            {
                HeadResolver = (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult<string?>(null);
                }
            });

            await store.SaveAsync(Sample());
            await store.SaveAsync(Sample());
            store.ResetHeads();
            await store.SaveAsync(Sample());

            Assert.Equal(2, calls);
        }
    }
}
