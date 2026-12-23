using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Runs a worker's long-lived parts as one lifetime. The first to end stops the others.
static class WorkerParticipants
{
    internal static async Task RunAsync(
        ILogger? logger,
        CancellationToken stoppingToken,
        params Func<CancellationToken, Task>[] participants
    )
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var running = Array.ConvertAll(participants, start => start(lifetime.Token));
        _ = await Task.WhenAny(running).ConfigureAwait(false);
        Exception? cancellationFailure = null;

        try
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cancellationFailure = exception;
            PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Cleanup, exception,
                logger);
        }

        // Cancelling application callbacks may fail. The hosted lifetime still includes every
        // participant's asynchronous cleanup, and the participant's original fault stays primary.
        var completion = Task.WhenAll(running);
        Exception? failure = null;

        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && completion.IsCanceled)
        {
        }
        catch (Exception exception)
        {
            failure = exception;

            foreach (var secondary in completion.Exception?.InnerExceptions ?? [])
            {
                if (!ReferenceEquals(exception, secondary))
                    ProcessorFailureException.RecordCleanup(exception, secondary);
            }
        }

        if (failure is not null)
        {
            if (cancellationFailure is not null)
                ProcessorFailureException.RecordCleanup(failure, cancellationFailure);

            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (cancellationFailure is not null)
            ExceptionDispatchInfo.Capture(cancellationFailure).Throw();

        if (!stoppingToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The workload coordinator or tenant directory stopped unexpectedly.");
        }
    }
}
