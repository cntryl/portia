using System.Numerics;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Samples the host once a second so admission can adapt. A failed sample leaves the target as it is, except that
// a full pause ends once its evidence is too old. The same loop takes capacity back from stalled work.
sealed partial class HostPressureMonitor(WorkerAdmission passes, IWorkerHostPressureSampler sampler, TimeProvider clock, ILogger? logger)
{
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Worker host pressure sampling failed; admission remains at its current target")]
    static partial void LogPressureSamplingFailure(ILogger logger, Exception exception);

    internal async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), clock, ct).ConfigureAwait(false);
            passes.ReleaseStalled();

            try
            {
                passes.ObserveHostPressure(sampler.Sample());
                failures = 0;
            }
            catch (Exception exception) when (!FatalFailure.Contains(exception) &&
                (exception is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                passes.ObserveMissingSample();
                failures = failures == int.MaxValue ? failures : failures + 1;

                if (logger is not null && BitOperations.IsPow2(failures))
                    LogPressureSamplingFailure(logger, exception);
            }
        }
    }
}
