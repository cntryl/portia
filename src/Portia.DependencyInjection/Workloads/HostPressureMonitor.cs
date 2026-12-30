using System.Numerics;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Samples the host and attempts reclaim before publishing a lower admission target.
sealed partial class HostPressureMonitor(WorkerAdmission passes, IWorkerHostPressureSampler sampler, TimeProvider clock,
    ILogger? logger, HostMemoryReclaimer? reclaimer = null)
{
    int _failures;
    int _missingReserveReadings;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Worker host pressure sampling failed")]
    static partial void LogPressureSamplingFailure(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2010, Level = LogLevel.Warning,
        Message = "Worker admission restricted to {Target} by {Reason}. Estimated memory headroom: {AvailableMemory} of {MemoryLimit} bytes")]
    static partial void LogPressureRestriction(ILogger logger, int target, string reason, long availableMemory, long memoryLimit);

    [LoggerMessage(EventId = 2011, Level = LogLevel.Information,
        Message = "Worker memory reclaim {Outcome} in {DurationMs} ms. Headroom before {BeforeBytes}, after {AfterBytes}, observed gain {GainedBytes}, limit {LimitBytes}, raw usage {RawBytes}, managed bytes {ManagedBytes}, managed committed bytes {CommittedBytes}")]
    static partial void LogReclaim(ILogger logger, string outcome, double durationMs, long beforeBytes, long afterBytes,
        long gainedBytes, long limitBytes, long? rawBytes, long managedBytes, long committedBytes, Exception? exception);

    [LoggerMessage(EventId = 2012, Level = LogLevel.Warning,
        Message = "Worker memory emergency is active and a trusted headroom reading is unavailable")]
    static partial void LogMissingReserve(ILogger logger);

    [LoggerMessage(EventId = 2013, Level = LogLevel.Information,
        Message = "Worker memory admission reopened at {Target}. Estimated memory headroom: {AvailableMemory} of {MemoryLimit} bytes")]
    static partial void LogMemoryRecovery(ILogger logger, int target, long availableMemory, long memoryLimit);

    internal async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), clock, ct).ConfigureAwait(false);
            SampleNow(ct);
            passes.ReleaseStalled();
        }
    }

    internal void SampleNow(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var previous = logger is null ? null : passes.ObserveWorker();
        WorkerHostPressureSample sample;

        try
        {
            sample = sampler.Sample();

            if ((reclaimer ?? HostMemoryReclaimer.Process).TryReclaim(sample, sampler, ct) is { } attempt)
            {
                ReportReclaim(sample, attempt);
                sample = attempt.After;
            }

            passes.ObserveHostPressure(sample);
            AdmissionMetrics.RecordMemory(sample);
            _failures = 0;
        }
        catch (Exception exception) when (!FatalFailure.Contains(exception) &&
            (exception is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            passes.ObserveMissingSample();
            _failures = Next(_failures);

            if (logger is not null && BitOperations.IsPow2(_failures))
                ReportSamplingFailure(logger, exception);

            ReportReserveReading(previous, trusted: false);
            return;
        }

        ReportReserveReading(previous, sample.TrustedMemoryHeadroom);

        if (logger is not null && previous is not null)
            ReportRestriction(logger, previous, sample);
    }

    void ReportReserveReading(ProcessorWorkerAdmissionStatus? previous, bool trusted)
    {
        if (trusted || previous?.Reason != "host_memory_emergency")
        {
            _missingReserveReadings = 0;
            return;
        }

        _missingReserveReadings = Next(_missingReserveReadings);

        try
        {
            if (logger is not null && (BitOperations.IsPow2(_missingReserveReadings) || _missingReserveReadings % 60 == 0))
                LogMissingReserve(logger);
        }
        catch (Exception ex) when (!FatalFailure.Contains(ex))
        {
            // Keep monitoring even if the warning sink is unavailable.
        }
    }

    static int Next(int count) => count == int.MaxValue ? count : count + 1;

    void ReportReclaim(WorkerHostPressureSample before, HostMemoryReclaimer.Attempt attempt)
    {
        AdmissionMetrics.RecordReclaim(attempt);

        try
        {
            if (logger is not null)
            {
                LogReclaim(logger, attempt.Outcome, attempt.Duration.TotalMilliseconds, before.AvailableMemoryBytes,
                    attempt.After.AvailableMemoryBytes, attempt.AdditionalHeadroom, attempt.After.MemoryLimitBytes,
                    attempt.After.RawMemoryUsageBytes, attempt.ManagedBytes, attempt.ManagedCommittedBytes, attempt.Failure);
            }
        }
        catch (Exception ex) when (!FatalFailure.Contains(ex))
        {
            // Reclaim results still reach admission when the log sink is unavailable.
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

        if (current.Target == previous.Target && current.Reason == previous.Reason)
            return;

        try
        {
            if (current.Reason == "host_memory_recovery" || previous.Target == 0 && current.Target > 0)
                LogMemoryRecovery(logger, current.Target, sample.AvailableMemoryBytes, sample.MemoryLimitBytes);
            else if (current.Target <= 1 && (sample.PressureReason is not null || current.Reason is "host_memory_critical" or "host_memory_emergency"))
                LogPressureRestriction(logger, current.Target, current.Reason, sample.AvailableMemoryBytes, sample.MemoryLimitBytes);
        }
        catch (Exception ex) when (!FatalFailure.Contains(ex))
        {
            // A logging sink must not interrupt host pressure observation.
        }
    }
}
