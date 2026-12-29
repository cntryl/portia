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
        var running = Array.ConvertAll(participants, start => Start(start, lifetime.Token));
        var first = await Task.WhenAny(running).ConfigureAwait(false);
        Exception? cancellationFailure = null;
        Exception? loggingFailure = null;

        try
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cancellationFailure = exception;

            try
            {
                PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Cleanup, exception,
                    logger);
            }
            catch (Exception diagnostic)
            {
                loggingFailure = diagnostic;
            }
        }

        // Cancelling application callbacks may fail. The hosted lifetime still includes every
        // participant's asynchronous cleanup, and the participant's original fault stays primary.
        var completion = Task.WhenAll(running);
        var failure = first.Exception?.InnerExceptions[0];

        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && completion.IsCanceled)
        {
        }
        catch (Exception exception)
        {
            failure ??= exception;

            foreach (var secondary in completion.Exception?.InnerExceptions ?? [])
            {
                if (!ReferenceEquals(failure, secondary))
                    ProcessorFailureException.RecordCleanup(failure, secondary);
            }
        }

        failure ??= cancellationFailure;

        if (failure is not null)
        {
            if (cancellationFailure is not null && !ReferenceEquals(failure, cancellationFailure))
                ProcessorFailureException.RecordCleanup(failure, cancellationFailure);

            if (loggingFailure is not null && !ReferenceEquals(failure, loggingFailure))
                ProcessorFailureException.RecordCleanup(failure, loggingFailure);

            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (!stoppingToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The workload coordinator or tenant directory stopped unexpectedly.");
        }
    }

    static Task Start(Func<CancellationToken, Task> start, CancellationToken ct)
    {
        try
        {
            return start(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled(ct);
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }
}
