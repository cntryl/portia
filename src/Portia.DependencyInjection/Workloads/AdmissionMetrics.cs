using System.Diagnostics.Metrics;

namespace Cntryl.Portia;

static class AdmissionMetrics
{
    static readonly Counter<long> Decisions = PortiaTelemetry.Meter.CreateCounter<long>("portia.admission.decision", "{decision}");

    static readonly Histogram<double> Delay = PortiaTelemetry.Meter.CreateHistogram("portia.admission.queue.duration",
        "s", null, null, PortiaTelemetry.LatencyBuckets);

    static readonly Gauge<long> Target = PortiaTelemetry.Meter.CreateGauge<long>("portia.admission.target", "{pass}",
        "Passes the worker currently admits at once");

    static readonly Gauge<long> Maximum = PortiaTelemetry.Meter.CreateGauge<long>("portia.admission.maximum", "{pass}",
        "Passes the worker admits at once without host pressure");

    static readonly Gauge<long> MemoryPaused = PortiaTelemetry.Meter.CreateGauge<long>("portia.admission.memory_paused",
        null, "1 while the worker protects its emergency memory reserve, otherwise 0");

    static readonly Gauge<long> MemoryLimit = PortiaTelemetry.Meter.CreateGauge<long>("portia.worker.memory.limit", "By");
    static readonly Gauge<long> MemoryHeadroom = PortiaTelemetry.Meter.CreateGauge<long>("portia.worker.memory.headroom", "By");
    static readonly Gauge<long> MemoryUsage = PortiaTelemetry.Meter.CreateGauge<long>("portia.worker.memory.cgroup.usage", "By");
    static readonly Histogram<double> ReclaimDuration = PortiaTelemetry.Meter.CreateHistogram("portia.worker.memory.reclaim.duration",
        "s", null, null, PortiaTelemetry.LatencyBuckets);
    static readonly Histogram<long> ReclaimHeadroom = PortiaTelemetry.Meter.CreateHistogram<long>("portia.worker.memory.reclaim.headroom", "By");

    // A failing listener cannot abort admission or leak an already granted permit.
    internal static void Record(string reason)
    {
        try
        {
            Decisions.Add(1, new KeyValuePair<string, object?>("portia.reason", reason));
        }
        catch (Exception)
        {
        }
    }

    internal static void RecordWait(string dependency, TimeSpan waited)
    {
        try
        {
            Delay.Record(waited.TotalSeconds, new KeyValuePair<string, object?>("portia.dependency", dependency));
        }
        catch (Exception)
        {
        }
    }

    internal static void RecordLimit(int target, int maximum, bool memoryPaused)
    {
        try
        {
            Target.Record(target);
            Maximum.Record(maximum);
            MemoryPaused.Record(memoryPaused ? 1 : 0);
        }
        catch (Exception)
        {
        }
    }

    internal static void RecordMemory(WorkerHostPressureSample sample)
    {
        try
        {
            if (sample.MemoryLimitBytes > 0)
            {
                var source = new KeyValuePair<string, object?>("portia.source", sample.TrustedMemoryHeadroom ? "measured" : "gc");
                MemoryLimit.Record(sample.MemoryLimitBytes, source);
                MemoryHeadroom.Record(sample.AvailableMemoryBytes, source);
            }

            if (sample.RawMemoryUsageBytes is { } usage)
                MemoryUsage.Record(usage);
        }
        catch (Exception)
        {
        }
    }

    internal static void RecordReclaim(HostMemoryReclaimer.Attempt attempt)
    {
        try
        {
            var outcome = new KeyValuePair<string, object?>("portia.outcome", attempt.Outcome);
            ReclaimDuration.Record(attempt.Duration.TotalSeconds, outcome);
            ReclaimHeadroom.Record(attempt.AdditionalHeadroom, outcome);
        }
        catch (Exception)
        {
        }
    }
}
