using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AuditFlow.UnitTests.Infrastructure;

namespace AuditFlow.UnitTests
{
    /// <summary>Metric listeners are process-wide, so these tests run sequentially and assert lower bounds.</summary>
    [CollectionDefinition(nameof(DiagnosticsCollection), DisableParallelization = true)]
    public sealed class DiagnosticsCollection
    {
    }

    [Collection(nameof(DiagnosticsCollection))]
    public class DiagnosticsTests
    {
        private static BufferedAuditStoreOptions Quiet(int capacity = 10_000, BufferedAuditOverflowMode mode = BufferedAuditOverflowMode.Wait) => new BufferedAuditStoreOptions
        {
            MaxQueueCapacity = capacity,
            OverflowMode = mode,
            FlushInterval = TimeSpan.FromHours(1)
        };

        private sealed class MetricRecorder : IDisposable
        {
            private readonly MeterListener _listener = new MeterListener();
            public readonly ConcurrentDictionary<string, double> Totals = new ConcurrentDictionary<string, double>();
            public readonly ConcurrentBag<KeyValuePair<string, object?>> Tags = new ConcurrentBag<KeyValuePair<string, object?>>();

            public MetricRecorder(string storeName)
            {
                _listener.InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == AuditDiagnostics.SourceName) listener.EnableMeasurementEvents(instrument);
                };
                _listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => Add(instrument, value, tags, storeName));
                _listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => Add(instrument, value, tags, storeName));
                _listener.Start();
            }

            private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, string storeName)
            {
                bool match = false;
                foreach (var tag in tags)
                {
                    Tags.Add(tag);
                    if (tag.Key == AuditDiagnostics.StoreTag && Equals(tag.Value, storeName)) match = true;
                }
                if (!match) return;
                Totals.AddOrUpdate(instrument.Name, value, (_, current) => current + value);
                Totals.AddOrUpdate(instrument.Name + ".count", 1, (_, current) => current + 1);
            }

            public double Get(string name) => Totals.TryGetValue(name, out var v) ? v : 0;

            public void Dispose() => _listener.Dispose();
        }

        [Fact]
        public void Diagnostics_AreEnabledOnModernTargets()
        {
            Assert.True(AuditDiagnostics.IsEnabled);
            Assert.Equal("AuditFlow", AuditDiagnostics.SourceName);
        }

        [Fact]
        public async Task BufferedStore_RecordsSavedEntries_BatchDuration_FlushErrors_AndDrops()
        {
            using var recorder = new MetricRecorder("BufferedAuditStore");

            using (var store = new BufferedAuditStore(new RecordingStore(), Quiet()))
            {
                for (int i = 0; i < 5; i++) await store.SaveAsync(Entries.Make(pk: i.ToString()));
                await store.FlushAsync();
            }
            Assert.True(recorder.Get(AuditDiagnostics.EntriesSavedInstrument) >= 5);
            Assert.True(recorder.Get(AuditDiagnostics.BatchDurationInstrument + ".count") >= 1);

            using (var failing = new BufferedAuditStore(new ThrowingStore(), Quiet()))
            {
                await failing.SaveAsync(Entries.Make());
                await Assert.ThrowsAsync<InvalidOperationException>(() => failing.FlushAsync());
            }
            Assert.True(recorder.Get(AuditDiagnostics.FlushErrorsInstrument) >= 1);

            using (var tiny = new BufferedAuditStore(new RecordingStore(), Quiet(capacity: 1, mode: BufferedAuditOverflowMode.DropNewest)))
            {
                tiny.Save(Entries.Make());
                tiny.Save(Entries.Make());
                tiny.Save(Entries.Make());
                Assert.Equal(2, tiny.DroppedCount);
            }
            Assert.True(recorder.Get(AuditDiagnostics.EntriesDroppedInstrument) >= 2);
        }

        [Fact]
        public async Task MetricTags_NeverCarryTenantOrEntityIdentifiers()
        {
            using var recorder = new MetricRecorder("BufferedAuditStore");
            using (var store = new BufferedAuditStore(new RecordingStore(), Quiet()))
            {
                store.Save(Entries.Make(pk: "secret-key-42", tenant: "tenant-xyz", actor: "actor-1"));
                await store.FlushAsync();
            }

            Assert.NotEmpty(recorder.Tags);
            Assert.All(recorder.Tags, tag =>
            {
                Assert.Contains(tag.Key, new[] { AuditDiagnostics.StoreTag, AuditDiagnostics.OperationTag });
                Assert.DoesNotContain("tenant-xyz", tag.Value?.ToString() ?? string.Empty);
                Assert.DoesNotContain("secret-key-42", tag.Value?.ToString() ?? string.Empty);
            });
        }

        [Fact]
        public async Task BufferedStore_EmitsFlushActivity_WhenListened()
        {
            var names = new ConcurrentBag<string>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == AuditDiagnostics.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => names.Add(activity.OperationName)
            };
            ActivitySource.AddActivityListener(listener);

            using (var store = new BufferedAuditStore(new RecordingStore(), Quiet()))
            {
                await store.SaveAsync(Entries.Make());
                await store.FlushAsync();
            }

            Assert.Contains("AuditFlow.Flush", names);
        }

        [Fact]
        public async Task BufferedStore_SupportsAwaitUsing_ThroughExplicitIAsyncDisposable()
        {
            var inner = new RecordingStore();
            await using (var store = new BufferedAuditStore(inner, Quiet()))
            {
                for (int i = 0; i < 4; i++) store.Save(Entries.Make(pk: i.ToString()));
                Assert.IsAssignableFrom<IAsyncDisposable>(store);
            }

            Assert.Equal(4, inner.Inner.Count);

            var second = new BufferedAuditStore(new RecordingStore(), Quiet());
            IAsyncDisposable asyncDisposable = second;
            await asyncDisposable.DisposeAsync();
            await second.DisposeAsync(); // public Task-returning method remains available and idempotent
            Assert.Throws<ObjectDisposedException>(() => second.Save(Entries.Make()));
        }
    }
}
