namespace Cntryl.Portia;

// Runs the workloads this worker owns. A coordinator that owns single workloads gets one loop for each.
// A shard gets steps instead, so its dispatcher decides when each workload runs next.
sealed class WorkloadRunner(WorkerRuntime worker, IDomainEventNotifier? notifier)
{
    internal CoordinatedWorkload Declare(WorkloadRegistration registration) => new(registration.Name, registration.Scope,
        (identity, ct) => RunAsync(registration, identity, ct),
        (identity, wake, ownership) => Assign(registration, identity, wake, ownership), registration.Descriptor.DeclaredPattern);

    async Task RunAsync(WorkloadRegistration registration, WorkloadIdentity identity, CancellationToken ct)
    {
        var execution = new OwnedWorkload(worker, notifier, registration, identity, new WorkloadOwnership(ct));
        Exception? failure = null;
        var woken = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var decision = await execution.StepAsync(woken, ct).ConfigureAwait(false);
                woken = decision.Woken;

                if (decision.Next == WorkloadPassTransition.Action.Stop)
                    break;

                if (decision.Next == WorkloadPassTransition.Action.Continue)
                {
                    // Return synchronous catch-up to the coordinator before acquiring another pass.
                    if (decision.Yield)
                        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

                    continue;
                }

                if (decision.Next == WorkloadPassTransition.Action.Delay)
                {
                    try
                    {
                        await Task.Delay(decision.Delay, worker.Clock, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                var subscription = execution.Notifications?.Subscription;

                if (subscription is null)
                {
                    try
                    {
                        await Task.Delay(registration.PollInterval, worker.Clock, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                var delay = Backstop(registration);

                // The backstop runs on the same clock as the delays above. CancelAfter uses the system clock,
                // so only custom clocks need a separate deadline.
                using var deadline = ReferenceEquals(worker.Clock, TimeProvider.System) ? null : new CancellationTokenSource(delay, worker.Clock);
                using var backstop = deadline is null ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

                if (deadline is null)
                    backstop.CancelAfter(delay);

                try
                {
                    await subscription.WaitAsync(backstop.Token).ConfigureAwait(false);
                    woken = true;
                }
                catch (OperationCanceledException error) when (!ct.IsCancellationRequested &&
                    backstop.IsCancellationRequested && !FatalFailure.Contains(error))
                {
                    // Sweep durable state in case a reconnect or bounded buffer lost a notification.
                }
                catch (OperationCanceledException error) when (ct.IsCancellationRequested && !FatalFailure.Contains(error))
                {
                    break;
                }
                catch (Exception ex) when (!FatalFailure.Contains(ex))
                {
                    PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Notification, ex,
                        worker.Logger);
                    await execution.Notifications!.ReleaseAsync().ConfigureAwait(false);

                    try
                    {
                        await Task.Delay(registration.PollInterval, worker.Clock, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await execution.EndAsync(failure).ConfigureAwait(false);
        }
    }

    ShardDispatch.Assignment Assign(
        WorkloadRegistration registration,
        WorkloadIdentity identity,
        Action wake,
        WorkloadOwnership ownership
    )
    {
        var turn = new DispatchTurn(worker.Passes, registration.Dependencies);
        var execution = new OwnedWorkload(worker, notifier, registration, identity, ownership, turn);
        var continuation = false;
        Exception? failure = null;
        return new ShardDispatch.Assignment(StepAsync, saveTime => execution.EndAsync(failure, saveTime))
        {
            Turn = turn,
            ObserveDependencyWait = execution.ObserveDependencyWait
        };

        async ValueTask<ShardDispatch.Schedule> StepAsync(bool woken, CancellationToken ct)
        {
            WorkloadPassTransition.Decision decision;

            try
            {
                decision = await execution.StepAsync(woken || continuation, ct).ConfigureAwait(false);
            }
            catch (WorkloadFailureException exception) when (!FatalFailure.Contains(exception))
            {
                failure = exception;
                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }

            continuation = decision.Woken;

            switch (decision.Next)
            {
                case WorkloadPassTransition.Action.Continue:
                    return new ShardDispatch.Schedule(TimeSpan.Zero);
                case WorkloadPassTransition.Action.Stop:
                    return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
                case WorkloadPassTransition.Action.Delay:
                    return new ShardDispatch.Schedule(decision.Delay);
            }

            if (execution.Notifications?.Subscription is IWorkloadWakeSubscription passive)
            {
                if (passive.TryWatch(wake))
                    return new ShardDispatch.Schedule(Backstop(registration), WakeOnCommit: true);

                await execution.Notifications.ReleaseAsync().ConfigureAwait(false);
            }

            return new ShardDispatch.Schedule(registration.PollInterval);
        }
    }

    // With a healthy subscription, passes run when woken. The backstop only recovers a lost notification,
    // so it is long and jittered between half and all of its interval to keep a fleet's sweeps apart.
    static TimeSpan Backstop(WorkloadRegistration registration)
    {
        var ticks = registration.BackstopInterval.Ticks;
        return TimeSpan.FromTicks(ticks / 2 + Random.Shared.NextInt64(ticks / 2 + 1));
    }
}
