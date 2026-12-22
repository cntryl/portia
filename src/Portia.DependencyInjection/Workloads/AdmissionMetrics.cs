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
        null, "1 while critically low memory pauses admission, otherwise 0");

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
}
