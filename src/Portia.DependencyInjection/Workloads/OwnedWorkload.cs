namespace Cntryl.Portia;

// One workload for as long as this worker owns it: its passes, notifications, status endpoint and telemetry.
sealed class OwnedWorkload
{
    readonly WorkerRuntime _worker;
    readonly WorkloadRegistration _registration;
    readonly WorkloadIdentity _identity;
    readonly string _telemetryScope;
    readonly ProcessorRuntimeStatus? _observation;
    readonly CancellationTokenSource? _statusLifetime;
    readonly ValueTask<IAsyncDisposable> _statusTask;
    readonly WorkloadPass _pass;
    readonly WorkloadPassTransition _transition;
    bool _ready;

    internal OwnedWorkload(
        WorkerRuntime worker,
        IDomainEventNotifier? notifier,
        WorkloadRegistration registration,
        WorkloadIdentity identity,
        WorkloadOwnership ownership,
        DispatchTurn? turn = null
    )
    {
        var ct = ownership.Stopping;
        _worker = worker;
        _registration = registration;
        _identity = identity;
        _telemetryScope = identity.Tenant is null ? "global" : "tenant";
        _observation = worker.Status?.Start(identity, registration.FailureAttemptLimit, worker.Clock,
            stallThreshold: worker.StallThreshold, ownership: ct);
        PortiaTelemetry.RecordWorkload(registration.Name, _telemetryScope, true, worker.Logger);
        Notifications = notifier is null ? null : new WorkloadNotifications(notifier, registration, worker.Clock, worker.Logger, ct);
        _statusLifetime = worker.StatusRpc is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pass = new WorkloadPass(worker.Scopes, worker.Passes, registration, identity, Notifications, _observation,
            worker.Logger, turn, ownership.Lost);
        _transition = new WorkloadPassTransition(_pass, registration, identity, worker.Clock, _observation, worker.Logger);
        _pass.ConfigureObservation();

        if (_statusLifetime is not null)
        {
#pragma warning disable CA2012 // EndAsync awaits it exactly once, and storing it avoids a task for each workload.
            _statusTask = ProcessorStatusEndpoint.RegisterAsync(worker.StatusRpc!, identity, registration.GetFailureDelay,
                worker.Clock, worker.Logger, _statusLifetime.Token);
#pragma warning restore CA2012
        }
    }

    internal WorkloadNotifications? Notifications { get; }

    internal void ObserveDependencyWait() => _observation?.Set("waiting_for_dispatch", "dispatch", "dependency_lane",
        "wait_for_capacity", failures: _transition.PendingFailures);

    internal async ValueTask<WorkloadPassTransition.Decision> StepAsync(bool woken, CancellationToken token)
    {
        var decision = await _transition.StepAsync(woken, token).ConfigureAwait(false);

        if (decision.Next == WorkloadPassTransition.Action.WaitForEvents)
        {
            if (!_ready && (Notifications is null || Notifications.Subscription is not null))
            {
                _ready = true;
                PortiaTelemetry.RecordWorkloadReady(_registration.Name, _telemetryScope, true);
            }

            _observation?.Set("idle", next: "wait_for_source");
        }

        if (decision.Next == WorkloadPassTransition.Action.Continue)
            _observation?.Set("waiting_for_dispatch", next: "continue_processing");

        return decision;
    }

    /// <param name="failure">The failure that ended the workload, if any.</param>
    /// <param name="saveTime">The time left for a last save, or null when nothing else shares it.</param>
    internal async ValueTask EndAsync(Exception? failure, TimeSpan? saveTime = null)
    {
        try
        {
            if (_statusLifetime is not null)
            {
                try
                {
                    await _statusLifetime.CancelAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    if (failure is not null)
                        ProcessorFailureException.RecordCleanup(failure, exception);

                    PortiaTelemetry.RecordRunnerFault(nameof(IProcessorStatusRpcRegistrar),
                        RunnerFaultStage.Cleanup,
                        exception, _worker.Logger);
                }

                await ProcessorStatusEndpoint.DisposeAsync(_statusTask, _worker.Logger, _statusLifetime.Token).ConfigureAwait(false);
            }

            if (failure is null)
                await _pass.FlushSkippedAsync(_worker.Clock, saveTime).ConfigureAwait(false);
        }
        catch (Exception exception) when (failure is not null)
        {
            ProcessorFailureException.RecordCleanup(failure, exception);
            PortiaTelemetry.RecordRunnerFault(nameof(IProcessorStatusRpcRegistrar), RunnerFaultStage.Cleanup,
                exception, _worker.Logger);
        }
        finally
        {
            try
            {
                if (Notifications is not null)
                    await Notifications.StopAsync(failure).ConfigureAwait(false);
            }
            finally
            {
                if (_observation is not null)
                    _worker.Status!.End(_identity, _observation);

                if (_ready)
                    PortiaTelemetry.RecordWorkloadReady(_registration.Name, _telemetryScope, false);

                _statusLifetime?.Dispose();
                PortiaTelemetry.RecordWorkload(_registration.Name, _telemetryScope, false, _worker.Logger);
            }
        }
    }
}
