using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// One transition owns the pass and recovery state for one coordinator assignment.
// The coordinator decides when to resume it; no retry or source wait holds a pass slot.
sealed partial class WorkloadPassTransition(
    WorkloadPass pass,
    WorkloadRegistration registration,
    WorkloadIdentity identity,
    TimeProvider clock,
    ProcessorRuntimeStatus? observation,
    ILogger? logger,
    Func<OperationalSession>? createSession = null,
    Func<Func<ValueTask<bool>>, CancellationToken, ValueTask<bool>>? acquireAttempt = null)
{
    [LoggerMessage(EventId = 2001, Level = LogLevel.Error,
        Message = "Workload {Component} failed during {Stage} on attempt {Attempt}; decision {Decision}, retry delay {Delay}, failure kind {FailureKind}, exception type {ExceptionType}, provider code {ProviderCode}")]
    static partial void LogFailureDecision(ILogger logger, string component, string stage, int attempt,
        string decision, TimeSpan delay, string failureKind, string exceptionType, string? providerCode);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Workload {Component} is waiting for a reader for event {EventName} schema version {Version}")]
    static partial void LogNewerSchemaWait(ILogger logger, string component, string eventName, int version);


    int _consecutiveFailures;
    OperationalSession? _session;
    (OperationalTarget Target, OperationalSession Session)? _pendingJournal;

    internal void EndOwnership() => _pendingJournal?.Session.EndOwnershipWait();

    internal async ValueTask<Decision> StepAsync(bool woken, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new Decision(Action.Stop);

        WorkloadPass.Result result;
        var completedInline = false;

        if (_pendingJournal is { } acquisition)
        {
            try
            {
                var processing = registration.Processing;
                var wait = await acquisition.Session.TryAcquireAsync(acquisition.Target, registration.Descriptor.Kind,
                    new OperationalProcessingSettings(processing.MaxBatchSize, processing.MaxEventsPerPass,
                        registration.FailureAttemptLimit, registration.PollInterval.Ticks,
                        registration.MaximumFailureDelay.Ticks),
                    null, ct, acquireAttempt).ConfigureAwait(false);

                if (wait is not null)
                {
                    var remaining = wait.NextRetryAt - clock.GetUtcNow();
                    return new Decision(Action.Delay, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, woken);
                }

                _session = acquisition.Session;
                _pendingJournal = null;
                return new Decision(Action.Continue, Woken: woken);
            }
            catch (Exception exception)
            {
                result = new WorkloadPass.Result(WorkloadPass.Disposition.Failed, Failure: exception);
            }
        }
        else
        {
            try
            {
                var execution = pass.RunAsync(_session, woken, ct);
                completedInline = execution.IsCompletedSuccessfully;
                result = await execution.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new Decision(Action.Stop);
            }

            if (result.JournalTarget is { } target)
            {
                // Demand survives probe cleanup failures, and retries keep the same owner ID.
                _pendingJournal = (target, createSession!());
            }

            if (result.Next == WorkloadPass.Disposition.AcquireJournal)
                return new Decision(Action.Continue, Woken: woken);
        }

        var failure = result.Failure;

        if (failure is OperationCanceledException && ct.IsCancellationRequested)
            return new Decision(Action.Stop);

        if (failure is ProcessorFailureException
            {
                Stage: ProcessorFailureStage.Reading,
                InnerException: NewerEventSchemaVersionException schema,
                CleanupException: null
            } && !FatalFailure.Contains(failure))
        {
            observation?.Set("waiting_for_event_schema", nameof(ProcessorFailureStage.Reading), schema.Message,
                "deploy_compatible_reader_and_drain", failures: _consecutiveFailures);

            if (logger is not null)
                LogNewerSchemaWait(logger, registration.Name, schema.EventName, schema.Version);

            return new Decision(Action.WaitForSchema, Timeout.InfiniteTimeSpan);
        }

        if (failure is OperationalJournalConfigurationException configuration)
            throw configuration;

        if (_session is null)
        {
            var size = failure as OperationalJournalSizeException
                       ?? (failure as ProcessorFailureException)?.InnerException as OperationalJournalSizeException;

            if (size is not null)
                throw new OperationalJournalConfigurationException("reading operational ownership state", size);
        }

        if (result.Next == WorkloadPass.Disposition.Deferred)
        {
            if (_session!.RetryAt is { } retryAt)
            {
                observation?.Set("retry_wait", next: "retry_processing", retryAt: retryAt,
                    failures: _session.State.ConsecutiveFailures);
            }
            else
            {
                observation?.Set("blocked", next: "wait_for_repair");
            }

            return new Decision(Action.Delay, registration.PollInterval);
        }

        if (result.Next == WorkloadPass.Disposition.AdmissionDeferred)
        {
            observation?.Set("deferred", "admission", "worker_queue_full", "retry_processing");
            var ticks = TimeSpan.FromMilliseconds(100).Ticks;
            var retry = TimeSpan.FromTicks(ticks / 2 + Random.Shared.NextInt64(ticks / 2 + 1));
            return new Decision(Action.Delay, retry, woken);
        }

        if (failure is not null)
            return await RecordFailureAsync(failure, result.ConfirmedCheckpoint, ct).ConfigureAwait(false);

        _consecutiveFailures = 0;

        return result.Next == WorkloadPass.Disposition.Continue
            ? new Decision(Action.Continue, Woken: !result.Yielded, Yield: completedInline)
            : new Decision(Action.WaitForEvents);
    }

    async ValueTask<Decision> RecordFailureAsync(
        Exception failure,
        ProjectionCheckpoint? confirmedCheckpoint,
        CancellationToken ct
    )
    {
        if (_session is not null)
        {
            await _session.RecordFailureAsync(failure, confirmedCheckpoint, ct).ConfigureAwait(false);
            _consecutiveFailures = _session.State.ConsecutiveFailures;
        }
        else
        {
            _consecutiveFailures++;
        }

        PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Workload);
        var terminal = IsTerminal(failure, _consecutiveFailures, registration, _session);
        var delay = terminal ? registration.PollInterval : registration.GetFailureDelay(_consecutiveFailures);
        var reason = failure switch
        {
            ProcessorFailureException { InnerException: OperationalJournalSizeException }
                or OperationalJournalSizeException => OperationalJournalSizeException.Reason,
            ProcessorFailureException { CommitOutcomeUnknown: true } => "commit_outcome_unknown",
            ProcessorFailureException { Error: { } error } => error.Kind.ToString(),
            ProcessorFailureException { InnerException: { } inner } => inner.GetType().Name,
            _ => failure.GetType().Name
        };
        var stage = failure is ProcessorFailureException processorFailure
            ? processorFailure.Stage.ToString() : "Pass";

        if (terminal)
        {
            observation?.Set("blocked", stage, reason,
                _session is null ? "inspect_and_restart_worker" : "preview_and_approve_repair",
                failures: _consecutiveFailures);
        }
        else
        {
            observation?.Set("retry_wait", stage, reason, "retry_processing", clock.GetUtcNow() + delay,
                _consecutiveFailures);
        }

        if (logger is not null)
        {
            var detail = _session?.LatestFailureDetail ?? OperationalFailureDetail.Capture(failure);
            LogFailureDecision(logger, registration.Name, stage, _consecutiveFailures,
                terminal ? "stop" : "retry", terminal ? TimeSpan.Zero : delay,
                failure is ProcessorFailureException { Error: { } error }
                    ? error.Kind.ToString() : failure.GetType().Name,
                detail.ExceptionType, detail.ProviderCode);
        }

        if (terminal && _session is null)
            throw new WorkloadFailureException(identity, _consecutiveFailures, failure);

        return new Decision(Action.Delay, delay);
    }

    // Retrying ends when the failure is permanent, when the attempt budget is spent, or when the journal has
    // blocked the processor on the attempt that just failed.
    static bool IsTerminal(
        Exception failure,
        int consecutiveFailures,
        WorkloadRegistration registration,
        OperationalSession? session
    ) =>
        FatalFailure.Contains(failure)
        || failure is ProcessorFailureException { IsTransient: false }
        || consecutiveFailures >= registration.FailureAttemptLimit
        || session is { State.Block: { } block } && session.State.Attempts[^1].Id == block.AttemptId;

    internal enum Action
    {
        WaitForEvents,
        Continue,
        Delay,
        WaitForSchema,
        Stop
    }

    internal readonly record struct Decision(Action Next, TimeSpan Delay = default, bool Woken = false, bool Yield = false);
}
