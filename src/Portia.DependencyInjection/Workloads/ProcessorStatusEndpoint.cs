using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Status endpoint availability is independent of workload progress.
static class ProcessorStatusEndpoint
{
    internal static async Task RunAsync(
        IProcessorStatusRpcRegistrar registrar,
        WorkloadIdentity identity,
        WorkloadRegistration registration,
        TimeProvider clock,
        ILogger? logger,
        CancellationToken ct
    )
    {
        IAsyncDisposable? endpoint = null;
        var failures = 0;

        try
        {
            while (endpoint is null)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    endpoint = await registrar.RegisterAsync(identity, ct).ConfigureAwait(false)
                               ?? throw new InvalidOperationException(
                                   "Processor status registration returned no endpoint.");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    PortiaTelemetry.RecordRunnerFault(nameof(IProcessorStatusRpcRegistrar),
                        RunnerFaultStage.Acquisition,
                        exception, logger);
                    failures = Math.Min(failures, 30) + 1;
                    await Task.Delay(registration.GetFailureDelay(failures), clock, ct).ConfigureAwait(false);
                }
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (endpoint is not null)
            {
                try
                {
                    await endpoint.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    PortiaTelemetry.RecordRunnerFault(nameof(IProcessorStatusRpcRegistrar), RunnerFaultStage.Cleanup,
                        exception, logger);
                }
            }
        }
    }
}
