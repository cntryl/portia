using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Runs each bootstrap until it succeeds or fails for good. A wait between attempts holds no pass slot.
sealed class BootstrapRunner(WorkerRuntime worker, ITransientExceptionClassifier[] classifiers)
{
    static readonly Action<ILogger, string, string?, int, string, Exception?> LogFailure =
        LoggerMessage.Define<string, string?, int, string>(LogLevel.Error, new EventId(2004, "BootstrapFailed"),
            "Bootstrap {Component} (tenant {Tenant}) failed after {Attempts} attempts with {FailureKind}");
    static readonly PortiaRetryOptions Retry = new();

    internal CoordinatedWorkload Declare(BootstrapRegistration registration) => new(registration.Name, registration.Scope,
        (identity, ct) => RunAsync(registration, identity, ct),
        (identity, _, ownership) => Assign(registration, identity, ownership.Stopping));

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
        var observation = worker.Status?.Start(identity, 1, worker.Clock, bootstrap: true,
            stallThreshold: worker.StallThreshold, ownership: ownership);
        observation?.SetAdmission(worker.Passes, Array.Empty<string>());
        var statusLifetime = worker.StatusRpc is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ownership);
        var statusTask = statusLifetime is null
            ? default
            : ProcessorStatusEndpoint.RegisterAsync(worker.StatusRpc!, identity, RetryDelay, worker.Clock, worker.Logger,
                statusLifetime.Token);

        var attempt = 0;
        return new ShardDispatch.Assignment(StepAsync, _ => EndAsync());

        async ValueTask<ShardDispatch.Schedule> StepAsync(bool _, CancellationToken ct)
        {
            if (attempt < int.MaxValue)
                attempt++;

            observation?.Set("processing", "bootstrap", next: "run_bootstrap", failures: attempt - 1);
            var outcome = await AttemptAsync(registration, identity, ct).ConfigureAwait(false);

            if (outcome is { Error: null, Exception: null, Prerequisite: null })
            {
                observation?.Set("completed", "bootstrap", next: "none");
                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }

            if (!outcome.Retryable || ct.IsCancellationRequested)
            {
                var reason = outcome.Prerequisite?.Reason ?? outcome.Prerequisite?.State.ToString() ??
                             outcome.Error?.Kind.ToString() ?? outcome.Exception?.GetType().Name ?? "unknown";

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
                outcome.Prerequisite?.Reason ?? outcome.Error?.Kind.ToString() ?? outcome.Exception?.GetType().Name,
                pending ? "check_prerequisites" : "retry_bootstrap", worker.Clock.GetUtcNow() + delay, attempt);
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
        CancellationToken ct
    )
    {
        using var permit = await worker.Passes.EnterAsync([], false, ct).ConfigureAwait(false);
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

    readonly record struct Outcome(
        RequestError? Error,
        Exception? Exception,
        bool Retryable,
        BootstrapPrerequisiteResult? Prerequisite = null);
}
