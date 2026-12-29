using System.Numerics;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Samples the host once a second so admission can adapt. Shedding ends once its evidence is too old.
// The same loop takes capacity back from stalled work.
sealed partial class HostPressureMonitor(WorkerAdmission passes, IWorkerHostPressureSampler sampler, TimeProvider clock, ILogger? logger)
{
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Worker host pressure sampling failed")]
    static partial void LogPressureSamplingFailure(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2010, Level = LogLevel.Warning,
        Message = "Worker admission restricted to {Target} by {Reason}. Estimated memory headroom: {AvailableMemory} of {MemoryLimit} bytes")]
    static partial void LogPressureRestriction(ILogger logger, int target, string reason, long availableMemory, long memoryLimit);

    internal async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), clock, ct).ConfigureAwait(false);
            passes.ReleaseStalled();
            var previous = logger is null ? null : passes.ObserveWorker();
            WorkerHostPressureSample sample;

            try
            {
                sample = sampler.Sample();
                passes.ObserveHostPressure(sample);
                failures = 0;
            }
            catch (Exception exception) when (!FatalFailure.Contains(exception) &&
                (exception is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                passes.ObserveMissingSample();
                failures = failures == int.MaxValue ? failures : failures + 1;

                if (logger is not null && BitOperations.IsPow2(failures))
                    ReportSamplingFailure(logger, exception);

                continue;
            }

            if (logger is not null && previous is not null)
                ReportRestriction(logger, previous, sample);
        }
    }

    static void ReportSamplingFailure(ILogger logger, Exception exception)
    {
        try
        {
            LogPressureSamplingFailure(logger, exception);
        }
        catch (Exception loggingFailure) when (!FatalFailure.Contains(loggingFailure))
        {
            // Sampling failures still age out stale pressure if the logging sink is also unavailable.
        }
    }

    void ReportRestriction(ILogger logger, ProcessorWorkerAdmissionStatus previous, WorkerHostPressureSample sample)
    {
        var current = passes.ObserveWorker();

        if (current.Target > 1 || current.Target > previous.Target ||
            (current.Target == previous.Target && current.Reason == previous.Reason) ||
            (current.Reason != "host_memory_critical" && sample.PressureReason is null) ||
            current.Reason is "host_memory_recovery" or "host_recovery")
        {
            return;
        }

        try
        {
            LogPressureRestriction(logger, current.Target, current.Reason, sample.AvailableMemoryBytes, sample.MemoryLimitBytes);
        }
        catch (Exception ex) when (!FatalFailure.Contains(ex))
        {
            // A logging sink must not interrupt host pressure observation.
        }
    }
}
