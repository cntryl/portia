using System.Diagnostics.Metrics;

namespace Cntryl.Portia;

static class AdmissionMetrics
{
    static readonly Counter<long> Decisions = PortiaTelemetry.Meter.CreateCounter<long>("portia.admission.decision");
    static readonly Histogram<double> Delay = PortiaTelemetry.Meter.CreateHistogram<double>("portia.admission.queue.duration", "s");

    internal static void Record(string reason, double? duration = null)
    {
        try
        {
            if (duration is { } seconds)
                Delay.Record(seconds);
            else
                Decisions.Add(1, new KeyValuePair<string, object?>("portia.reason", reason));
        }
        catch (Exception)
        {
            // A failing listener cannot abort admission or leak an already granted permit.
        }
    }
}
