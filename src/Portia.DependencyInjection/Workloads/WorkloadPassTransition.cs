using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// One transition owns the pass and its retry budget for one coordinator assignment.
// The coordinator decides when to resume it; no retry or source wait holds a pass slot.
sealed partial class WorkloadPassTransition(
    WorkloadPass pass,
    WorkloadRegistration registration,
    WorkloadIdentity identity,
    TimeProvider clock,
    ProcessorRuntimeStatus? observation,
    ILogger? logger)
{
    [LoggerMessage(EventId = 2001, Level = LogLevel.Error,
        Message = "Workload {Component} failed during {Stage} on attempt {Attempt}; decision {Decision}, retry delay {Delay}, failure kind {FailureKind}, exception type {ExceptionType}, provider code {ProviderCode}")]
    static partial void LogFailureDecision(ILogger logger, string component, string stage, int attempt,
        string decision, TimeSpan delay, string failureKind, string exceptionType, string? providerCode);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Workload {Component} is waiting for a reader for event {EventName} schema version {Version}")]
    static partial void LogNewerSchemaWait(ILogger logger, string component, string eventName, int version);

    int _consecutiveFailures;
    ProjectionCheckpoint? _failedAt;

    internal int? PendingFailures => _consecutiveFailures == 0 ? null : _consecutiveFailures;

    internal async ValueTask<Decision> StepAsync(bool woken, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new Decision(Action.Stop);

        WorkloadPass.Result result;
        bool completedInline;

        try
        {
            var execution = pass.RunAsync(woken, ct);
            completedInline = execution.IsCompletedSuccessfully;
            result = await execution.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new Decision(Action.Stop);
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

            return new Decision(Action.Delay, Timeout.InfiniteTimeSpan);
        }

        if (result.Next == WorkloadPass.Disposition.AdmissionDeferred)
        {
            observation?.Set("deferred", "admission", "worker_queue_full", "retry_processing");
            var ticks = TimeSpan.FromMilliseconds(100).Ticks;
            var retry = TimeSpan.FromTicks(ticks / 2 + Random.Shared.NextInt64(ticks / 2 + 1));
            return new Decision(Action.Delay, retry, woken);
        }

        if (result.Next == WorkloadPass.Disposition.PreparationDeferred)
        {
            observation?.Set("deferred", "prepare_schema", "preparation_queue_full", "retry_processing");
            return new Decision(Action.Delay, TimeSpan.FromSeconds(1 + Random.Shared.NextDouble()), woken);
        }

        if (result.Next == WorkloadPass.Disposition.Abandoned)
        {
            // Not a failed attempt. The work that waits for the connection goes first.
            observation?.Set("deferred", "projection_batch", "connection_needed_by_other_projectors", "retry_processing");
            return new Decision(Action.Delay, TimeSpan.FromSeconds(1 + Random.Shared.NextDouble()), woken);
        }

        if (failure is not null)
            return RecordFailure(failure);

        _consecutiveFailures = 0;
        _failedAt = null;

        return result.Next == WorkloadPass.Disposition.Continue
            ? new Decision(Action.Continue, Woken: !result.Yielded, Yield: completedInline)
            : new Decision(Action.WaitForEvents);
    }

    Decision RecordFailure(Exception failure)
    {
        // Attempts count against one position. A processor that failed further along has made progress.
        if (failure is ProcessorFailureException { Checkpoint: { } reached })
        {
            if (_failedAt is { } previous && previous != reached)
                _consecutiveFailures = 0;

            _failedAt = reached;
        }

        _consecutiveFailures++;
        PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Workload);
        // A permanent failure or a spent attempt budget suspends the workload until it is assigned again.
        var terminal = FatalFailure.Contains(failure)
                       || failure is ProcessorFailureException { IsTransient: false }
                       || _consecutiveFailures >= registration.FailureAttemptLimit;
        var delay = terminal ? TimeSpan.Zero : registration.GetFailureDelay(_consecutiveFailures);
        var reason = failure switch
        {
            ProcessorFailureException { CommitOutcomeUnknown: true } => "commit_outcome_unknown",
            ProcessorFailureException { Error: { } error } => error.Kind.ToString(),
            ProcessorFailureException { InnerException: { } inner } => inner.GetType().Name,
            _ => failure.GetType().Name
        };
        var stage = failure is ProcessorFailureException processorFailure
            ? processorFailure.Stage.ToString() : "Pass";

        if (terminal)
        {
            observation?.Set("blocked", stage, reason, "inspect_and_restart_worker", failures: _consecutiveFailures);
        }
        else
        {
            observation?.Set("retry_wait", stage, reason, "retry_processing", clock.GetUtcNow() + delay,
                _consecutiveFailures);
        }

        if (logger is not null)
        {
            var (exceptionType, providerCode) = FailureLogDetail.Capture(failure);
            LogFailureDecision(logger, registration.Name, stage, _consecutiveFailures,
                terminal ? "stop" : "retry", delay,
                failure is ProcessorFailureException { Error: { } error }
                    ? error.Kind.ToString() : failure.GetType().Name,
                exceptionType, providerCode);
        }

        if (terminal)
            throw new WorkloadFailureException(identity, _consecutiveFailures, failure);

        return new Decision(Action.Delay, delay);
    }

    internal enum Action
    {
        WaitForEvents,
        Continue,
        Delay,
        Stop
    }

    internal readonly record struct Decision(Action Next, TimeSpan Delay = default, bool Woken = false, bool Yield = false);
}
