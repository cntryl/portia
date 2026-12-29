using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Providers with a shared reader can wake a dispatcher without a pending task per subscription.
interface IWorkloadWakeSubscription
{
    bool TryWatch(Action wake);
}

sealed class WorkloadNotifications(
    IDomainEventNotifier notifier,
    WorkloadRegistration registration,
    TimeProvider clock,
    ILogger? logger,
    CancellationToken ownership
)
{
    (CancellationTokenSource Lifetime, Task<IDomainEventSubscription?> Task)? _pending;
    readonly long _started = clock.GetTimestamp();
    TimeSpan _retryAt;
    int _failures;

    internal IDomainEventSubscription? Subscription { get; private set; }

    // The initial consumer stops before processing begins. The subscription itself belongs to
    // ownership, so a pending attachment survives admission and is observed by RefreshAsync.
    internal async Task WatchAsync(EventStreamPattern pattern, CancellationToken ct)
    {
        await RefreshAsync(pattern).ConfigureAwait(false);
        var attached = Subscription;

        if (_pending is { } pending)
            attached = await pending.Task.WaitAsync(ct).ConfigureAwait(false);

        if (attached is null)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return;
        }

        await attached.WaitAsync(ct).ConfigureAwait(false);
    }

    internal async ValueTask EndWatchAsync(Task watch, CancellationTokenSource lifetime)
    {
        try
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (lifetime.IsCancellationRequested && !FatalFailure.Contains(error))
        {
        }
        catch (Exception error) when (!FatalFailure.Contains(error))
        {
            PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Notification, error, logger);
            await ReleaseAsync().ConfigureAwait(false);
        }
    }

    // Observe an attached subscription before the next checkpointed pass. The pass can still run
    // while attachment is pending, and can wait for wakeups only after catching up with it attached.
    internal async ValueTask RefreshAsync(EventStreamPattern pattern)
    {
        if (Subscription is not null)
            return;

        if (_pending is null)
        {
            if (clock.GetElapsedTime(_started) < _retryAt)
                return;

            ownership.ThrowIfCancellationRequested();
            var attempt = CancellationTokenSource.CreateLinkedTokenSource(ownership);
            _pending = (attempt, AttachAsync(pattern, attempt.Token));
        }

        if (_pending is not { Task.IsCompleted: true } completed)
            return;

        // Shutdown owns the result once revocation is observed, including transport failures.
        ownership.ThrowIfCancellationRequested();
        _pending = null;
        using var lifetime = completed.Lifetime;
        Subscription = await completed.Task.ConfigureAwait(false);

        if (Subscription is not null)
        {
            _failures = 0;
        }
        else
        {
            _failures = Math.Min(_failures, 30) + 1;
            _retryAt = clock.GetElapsedTime(_started) + registration.GetFailureDelay(_failures);
        }
    }

    internal async ValueTask ReleaseAsync(Exception? failure = null)
    {
        var subscription = Subscription;
        Subscription = null;

        if (subscription is null)
            return;

        try
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RecordCleanup(failure, exception);
        }
    }

    internal async ValueTask StopAsync(Exception? failure)
    {
        var pending = _pending;
        _pending = null;

        if (pending is { } attachment)
        {
            using var lifetime = attachment.Lifetime;

            try
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RecordCleanup(failure, exception);
            }

            try
            {
                Subscription = await attachment.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                RecordCleanup(failure, exception);
            }
        }

        await ReleaseAsync(failure).ConfigureAwait(false);
    }

    async Task<IDomainEventSubscription?> AttachAsync(EventStreamPattern pattern, CancellationToken ct)
    {
        try
        {
            return await notifier.SubscribeAsync(pattern, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested && !FatalFailure.Contains(exception))
        {
            PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Notification, exception,
                logger);
            return null;
        }
    }

    void RecordCleanup(Exception? failure, Exception cleanup)
    {
        if (failure is not null)
            ProcessorFailureException.RecordCleanup(failure, cleanup);

        PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Cleanup, cleanup, logger);
    }
}
