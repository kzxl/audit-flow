using System;
using System.Collections.Generic;
using System.Diagnostics;
#if NET8_0_OR_GREATER
using System.Diagnostics.Metrics;
#endif

namespace AuditFlow
{
    /// <summary>
    /// OpenTelemetry-compatible instrumentation for AuditFlow. On .NET 8 and later an <c>ActivitySource</c> and a
    /// <c>Meter</c>, both named <see cref="SourceName"/>, are active; on <c>netstandard2.0</c> every member is a
    /// no-op (no external dependency is taken).
    /// </summary>
    /// <remarks>
    /// Metric tags are intentionally low-cardinality: only <see cref="StoreTag"/> (the store type name) and
    /// <see cref="OperationTag"/> are emitted. Tenant identifiers, entity keys and actor identifiers are never
    /// attached to metrics.
    /// </remarks>
    public static class AuditDiagnostics
    {
        /// <summary>Name of the <c>ActivitySource</c> and the <c>Meter</c>.</summary>
        public const string SourceName = "AuditFlow";

        /// <summary>Counter of entries persisted (unit <c>{entry}</c>).</summary>
        public const string EntriesSavedInstrument = "auditflow.entries.saved";

        /// <summary>Histogram of batch write durations (unit <c>ms</c>).</summary>
        public const string BatchDurationInstrument = "auditflow.batch.duration";

        /// <summary>Counter of failed background flushes (unit <c>{error}</c>).</summary>
        public const string FlushErrorsInstrument = "auditflow.flush.errors";

        /// <summary>Counter of entries discarded because a buffer was full (unit <c>{entry}</c>).</summary>
        public const string EntriesDroppedInstrument = "auditflow.entries.dropped";

        /// <summary>Tag carrying the store type name.</summary>
        public const string StoreTag = "auditflow.store";

        /// <summary>Tag carrying the operation name.</summary>
        public const string OperationTag = "auditflow.operation";

#if NET8_0_OR_GREATER
        private static readonly string? Version = typeof(AuditDiagnostics).Assembly.GetName().Version?.ToString();
        private static readonly ActivitySource Source = new ActivitySource(SourceName, Version);
        private static readonly Meter MeterInstance = new Meter(SourceName, Version);

        private static readonly Counter<long> EntriesSaved =
            MeterInstance.CreateCounter<long>(EntriesSavedInstrument, "{entry}", "Number of audit entries persisted.");

        private static readonly Histogram<double> BatchDuration =
            MeterInstance.CreateHistogram<double>(BatchDurationInstrument, "ms", "Duration of audit batch writes.");

        private static readonly Counter<long> FlushErrors =
            MeterInstance.CreateCounter<long>(FlushErrorsInstrument, "{error}", "Number of failed audit flushes.");

        private static readonly Counter<long> EntriesDropped =
            MeterInstance.CreateCounter<long>(EntriesDroppedInstrument, "{entry}", "Number of audit entries discarded on overflow.");
#endif

        /// <summary><c>true</c> when the instrumentation is active on the running target framework.</summary>
        public static bool IsEnabled
        {
            get
            {
#if NET8_0_OR_GREATER
                return true;
#else
                return false;
#endif
            }
        }

        /// <summary>Records persisted entries for a store.</summary>
        /// <param name="storeName">Low-cardinality store name (for example the store type name).</param>
        /// <param name="count">Number of entries persisted.</param>
        public static void RecordEntriesSaved(string storeName, long count)
        {
#if NET8_0_OR_GREATER
            if (count > 0) EntriesSaved.Add(count, new KeyValuePair<string, object?>(StoreTag, storeName));
#endif
        }

        /// <summary>Records the duration of one batch write.</summary>
        public static void RecordBatchDuration(string storeName, TimeSpan duration)
        {
#if NET8_0_OR_GREATER
            BatchDuration.Record(duration.TotalMilliseconds, new KeyValuePair<string, object?>(StoreTag, storeName));
#endif
        }

        /// <summary>Records one failed flush.</summary>
        public static void RecordFlushError(string storeName)
        {
#if NET8_0_OR_GREATER
            FlushErrors.Add(1, new KeyValuePair<string, object?>(StoreTag, storeName));
#endif
        }

        /// <summary>Records entries discarded because a buffer was full.</summary>
        public static void RecordEntriesDropped(string storeName, long count)
        {
#if NET8_0_OR_GREATER
            if (count > 0) EntriesDropped.Add(count, new KeyValuePair<string, object?>(StoreTag, storeName));
#endif
        }

        /// <summary>
        /// Starts an activity named <c>AuditFlow.{operationName}</c> when a listener is attached. Returns <c>null</c>
        /// when nobody listens or on <c>netstandard2.0</c>. Dispose the result to stop the activity.
        /// </summary>
        public static IDisposable? StartActivity(string operationName, string storeName)
        {
#if NET8_0_OR_GREATER
            var activity = Source.StartActivity(SourceName + "." + operationName, ActivityKind.Internal);
            if (activity != null)
            {
                activity.SetTag(StoreTag, storeName);
                activity.SetTag(OperationTag, operationName);
            }
            return activity;
#else
            return null;
#endif
        }

        /// <summary>Returns a high-resolution timestamp for <see cref="GetElapsed"/>.</summary>
        public static long GetTimestamp() => Stopwatch.GetTimestamp();

        /// <summary>Returns the time elapsed since a timestamp obtained from <see cref="GetTimestamp"/>.</summary>
        public static TimeSpan GetElapsed(long startTimestamp)
        {
            long delta = Stopwatch.GetTimestamp() - startTimestamp;
            return TimeSpan.FromTicks((long)(delta * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
        }
    }
}
