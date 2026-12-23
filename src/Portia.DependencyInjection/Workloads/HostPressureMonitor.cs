using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Samples the host once a second so admission can adapt. A failed sample leaves the target as it is.
sealed partial class HostPressureMonitor(WorkerAdmission passes, IWorkerHostPressureSampler sampler, ILogger? logger)
{
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Worker host pressure sampling failed; admission remains at its current target")]
    static partial void LogPressureSamplingFailure(ILogger logger, Exception exception);

    internal async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);

            try
            {
                passes.ObserveHostPressure(sampler.Sample());
            }
            catch (Exception exception) when (!FatalFailure.Contains(exception) &&
                (exception is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                if (logger is not null)
                    LogPressureSamplingFailure(logger, exception);
            }
        }
    }
}
