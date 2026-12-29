using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Runs each bootstrap until it succeeds or fails for good. A wait between attempts holds no pass slot.
sealed class BootstrapRunner(WorkerRuntime worker, ITransientExceptionClassifier[] classifiers)
{
    static readonly Action<ILogger, string, string?, int, string, Exception?> LogFailure =
        LoggerMessage.Define<string, string?, int, string>(LogLevel.Error, new EventId(2004, "BootstrapFailed"),
            "Bootstrap {Component} (tenant {Tenant}) failed after {Attempts} attempts with {FailureKind}");
    static readonly Action<ILogger, string, string?, int, string, TimeSpan, Exception?> LogRetry =
        LoggerMessage.Define<string, string?, int, string, TimeSpan>(LogLevel.Warning, new EventId(2006, "BootstrapRetry"),
            "Bootstrap {Component} (tenant {Tenant}) has not completed after {Attempts} attempts because of {FailureKind}; next attempt in {Delay}");
    static readonly Action<ILogger, string, string?, int, string, TimeSpan, Exception?> LogSlow =
        LoggerMessage.Define<string, string?, int, string, TimeSpan>(LogLevel.Warning, new EventId(2007, "BootstrapSlow"),
            "Bootstrap {Component} (tenant {Tenant}) is still running attempt {Attempt} in stage {Stage} after {Elapsed}");
    static readonly PortiaRetryOptions Retry = new();

    internal CoordinatedWorkload Declare(BootstrapRegistration registration) => new(registration.Name, registration.Scope,
        (identity, ct) => RunAsync(registration, identity, ct),
        (identity, _, ownership) => Assign(registration, identity, ownership.Stopping), Announced: true);

    async Task RunAsync(BootstrapRegistration registration, WorkloadIdentity identity, CancellationToken ct)
    {
        var assignment = Assign(registration, identity, ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var schedule = await assignment.Step(false, ct).ConfigureAwait(false);
                await Task.Delay(schedule.Delay, worker.Clock, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await assignment.End(TimeSpan.Zero).ConfigureAwait(false);
        }
    }

    ShardDispatch.Assignment Assign(BootstrapRegistration registration, WorkloadIdentity identity, CancellationToken ownership)
    {
        var observation = worker.Status?.Start(identity, 0, worker.Clock, bootstrap: true,
            stallThreshold: worker.StallThreshold, ownership: ownership);
        observation?.SetAdmission(worker.Passes, Array.Empty<string>());
        var statusLifetime = worker.StatusRpc is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ownership);
        var statusTask = statusLifetime is null
            ? default
            : ProcessorStatusEndpoint.RegisterAsync(worker.StatusRpc!, identity, RetryDelay, worker.Clock, worker.Logger,
                statusLifetime.Token);

        var attempt = 0;
        var turn = new DispatchTurn(worker.Passes, []);
        return new ShardDispatch.Assignment(StepAsync, _ => EndAsync()) { Turn = turn };

        async ValueTask<ShardDispatch.Schedule> StepAsync(bool _, CancellationToken ct)
        {
            if (attempt < int.MaxValue)
                attempt++;

            observation?.Set("waiting_for_admission", "bootstrap", next: "wait_for_capacity", failures: attempt - 1);
            var outcome = await AttemptAsync(registration, identity, observation, turn, attempt, ct).ConfigureAwait(false);

            // Supervision stops the worker for these. Parking the bootstrap would leave a broken process running.
            if (outcome.Exception is { } fatal && FatalFailure.Contains(fatal))
                throw new WorkloadFailureException(identity, attempt, fatal);

            if (outcome is { Error: null, Exception: null, Prerequisite: null })
            {
                observation?.Set("completed", "bootstrap", next: "none");
                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }

            var reason = outcome.Prerequisite?.Reason ?? outcome.Prerequisite?.State.ToString() ??
                         outcome.Error?.Kind.ToString() ?? outcome.Exception?.GetType().Name ?? "unknown";

            // It did not fail for good. The next owner runs it again.
            if (outcome.Retryable && ct.IsCancellationRequested)
                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);

            if (!outcome.Retryable)
            {
                if (worker.Logger is not null)
                {
                    LogFailure(worker.Logger, identity.Name, identity.Tenant?.Value, attempt,
                        reason, outcome.Exception);
                }

                observation?.Set("failed", outcome.Prerequisite is null ? "bootstrap" : "prerequisite",
                    reason, "intervene", failures: attempt);
                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }

            var delay = RetryDelay(attempt);
            var pending = outcome.Prerequisite?.State == BootstrapPrerequisiteState.Pending;
            observation?.Set(pending ? "pending" : "retry_wait",
                pending ? "prerequisite" : "bootstrap",
                reason, pending ? "check_prerequisites" : "retry_bootstrap", worker.Clock.GetUtcNow() + delay, attempt);

            // Attempts can repeat for as long as the outage lasts, so each warning waits for twice as many.
            if (worker.Logger is not null && BitOperations.IsPow2(attempt))
                LogRetry(worker.Logger, identity.Name, identity.Tenant?.Value, attempt, reason, delay, null);

            return new ShardDispatch.Schedule(delay);
        }

        async ValueTask EndAsync()
        {
            if (observation is not null)
                worker.Status?.End(identity, observation);

            if (statusLifetime is not null)
            {
                using var lifetime = statusLifetime;

                try
                {
                    await statusLifetime.CancelAsync().ConfigureAwait(false);
                }
                finally
                {
                    await ProcessorStatusEndpoint.DisposeAsync(statusTask, worker.Logger, statusLifetime.Token).ConfigureAwait(false);
                }
            }
        }
    }

    static TimeSpan RetryDelay(int attempt) =>
        RetryBackoff.Delay(Retry.InitialDelay, Retry.MaxDelay, attempt);

    async ValueTask<Outcome> AttemptAsync(
        BootstrapRegistration registration,
        WorkloadIdentity identity,
        ProcessorRuntimeStatus? observation,
        DispatchTurn turn,
        int attempt,
        CancellationToken ct
    )
    {
        using var permit = await turn.WaitAsync(worker.Passes.EnterAsync([], false, ct)).ConfigureAwait(false);
        await using var running = new RunningAttempt(worker, identity, observation, turn, permit, attempt);
        RequestError? error = null;
        Exception? failure = null;

        try
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = worker.Scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            services.GetRequiredService<WorkloadContext>().Initialize(identity, registration.Name);

            foreach (var prerequisiteType in registration.Prerequisites)
            {
                running.Enter("prerequisite");
                var prerequisite = (IBootstrapPrerequisite)services.GetRequiredService(prerequisiteType);
                BootstrapPrerequisiteResult readiness;

                try
                {
                    readiness = await prerequisite.CheckAsync(ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failure = exception;
                    return new Outcome(null, exception,
                        PortiaRetry.RetryReason(exception, classifiers) is not null);
                }

                if (readiness.State == BootstrapPrerequisiteState.Ready)
                    continue;

                return new Outcome(null, null, readiness.State == BootstrapPrerequisiteState.Pending,
                    readiness);
            }

            running.Enter("handler");
            var handler = registration.Resolve(services);
            ct.ThrowIfCancellationRequested();

            try
            {
                error = (await handler.HandleAsync(ct).ConfigureAwait(false)).Error;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = exception;
            }
        }
        catch (Exception scopeFailure) when (scopeFailure is not OperationCanceledException ||
            !ct.IsCancellationRequested || failure is not null)
        {
            // Scope failures cannot establish whether repeating the handler would be safe.
            return new Outcome(error, failure is null ? scopeFailure : new AggregateException(failure, scopeFailure),
                Retryable: false);
        }

        return new Outcome(error, failure,
            failure is null ? PortiaRetry.CanRetry(error) :
                PortiaRetry.RetryReason(failure, classifiers) is not null);
    }

    // A bootstrap can legitimately run for many minutes, or wait for a processor that needs the slot it holds.
    // Past the stall threshold it keeps running without its slot, so the rest of the worker keeps working.
    sealed class RunningAttempt : IAsyncDisposable
    {
        readonly WorkerRuntime _worker;
        readonly WorkloadIdentity _identity;
        readonly ProcessorRuntimeStatus? _observation;
        readonly DispatchTurn _turn;
        readonly WorkerAdmission.Permit _permit;
        readonly int _attempt;
        readonly long _started;
        readonly ITimer _timer;
        TimeSpan _next;
        volatile string _stage = "scope";

        internal RunningAttempt(
            WorkerRuntime worker,
            WorkloadIdentity identity,
            ProcessorRuntimeStatus? observation,
            DispatchTurn turn,
            WorkerAdmission.Permit permit,
            int attempt
        )
        {
            (_worker, _identity, _observation, _turn, _permit, _attempt) = (worker, identity, observation, turn, permit, attempt);
            _started = worker.Clock.GetTimestamp();
            _next = worker.StallThreshold ?? ProcessorRuntimeStatus.DefaultStallThreshold;
            observation?.SetPermit(true);
            Enter(_stage);
            _timer = worker.Clock.CreateTimer(static state => ((RunningAttempt)state!).OnSlow(), this,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Schedule();
        }

        internal void Enter(string stage)
        {
            _stage = stage;
            _observation?.Set("processing", stage, next: "run_bootstrap", failures: _attempt - 1);
        }

        public async ValueTask DisposeAsync()
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
            _observation?.SetPermit(false);
        }

        void OnSlow()
        {
            var elapsed = _worker.Clock.GetElapsedTime(_started);

            // One timer covers at most a day of a longer threshold.
            if (elapsed < _next)
            {
                Schedule();
                return;
            }

            _observation?.SetPermit(false);
            _permit.Dispose();
            _turn.Leave();

            try
            {
                if (_worker.Logger is not null)
                    LogSlow(_worker.Logger, _identity.Name, _identity.Tenant?.Value, _attempt, _stage, elapsed, null);
            }
            catch (Exception exception) when (!FatalFailure.Contains(exception))
            {
                // A failed log write on a timer thread must not end the process.
            }

            _next *= 2;
            Schedule();
        }

        void Schedule()
        {
            var limit = TimeSpan.FromDays(1);
            var remaining = _next - _worker.Clock.GetElapsedTime(_started);
            _ = _timer.Change(remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining > limit ? limit : remaining,
                Timeout.InfiniteTimeSpan);
        }
    }

    readonly record struct Outcome(
        RequestError? Error,
        Exception? Exception,
        bool Retryable,
        BootstrapPrerequisiteResult? Prerequisite = null);
}
