using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

sealed class ProcessorStatusHandler(
    IServiceScopeFactory scopes,
    IEnumerable<WorkloadRegistration> registrations,
    ProcessorRuntimeStatusRegistry runtime,
    TimeProvider? timeProvider = null,
    IEnumerable<BootstrapRegistration>? bootstraps = null,
    ScheduleRuntimeStatusRegistry? schedules = null) : IRequestHandler<GetProcessorStatus, ProcessorStatus>
{
    readonly WorkloadRegistration[] _registrations = [.. registrations];
    readonly BootstrapRegistration[] _bootstraps = [.. bootstraps ?? []];
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async ValueTask<Result<ProcessorStatus>> HandleAsync(
        IRequestContext<GetProcessorStatus> context,
        CancellationToken ct
    )
    {
        var request = context.Request;
        var registration = _registrations.FirstOrDefault(item => item.Name == request.Processor);
        var bootstrap = _bootstraps.FirstOrDefault(item => item.Name == request.Processor);
        var schedule = schedules?.Observe(request.Processor);

        if (registration is null && bootstrap is null && schedule is not null)
        {
            if (request.Tenant is not null)
                return RequestError.Validation("Schedule status requires its exact route without a separate tenant identity.");

            return new ProcessorStatus(request.Processor, "schedule", null, request.Processor, null,
                null)
            {
                Execution = new ProcessorExecutionStatus(schedule.ObservedAt is null
                        ? "awaiting_observation" : "observed", schedule.ObservedAt, "schedule", null,
                    "observe_next_firing", null, null, 1),
                Schedule = schedule
            };
        }

        if (registration is null && bootstrap is null)
            return RequestError.NotFound("The requested processor is not registered.");


        TenantId? tenant = null;

        if (request.Tenant is { } tenantValue)
        {
            if (!TenantId.TryParse(tenantValue, null, out var parsed))
                return RequestError.Validation("Processor status requires a valid tenant identity.");

            tenant = parsed;
        }


        var registeredScope = registration?.Scope ?? bootstrap!.Scope;

        if (registeredScope == WorkloadScope.PerTenant && tenant is null ||
            registeredScope == WorkloadScope.Global && tenant is not null)
        {
            return RequestError.Validation("Processor status must match the registered tenant or global scope.");
        }

        if (bootstrap is not null)
        {
            var bootstrapIdentity = new WorkloadIdentity(bootstrap.Name, tenant);
            var bootstrapLive = runtime.Observe(bootstrapIdentity);
            var bootstrapNow = _clock.GetUtcNow();
            return new ProcessorStatus(bootstrap.Name, "bootstrap", tenant?.Value, "bootstrap", null,
                null)
            {
                Owner = new ProcessorOwnerStatus(bootstrapLive is null ? null : true, bootstrapNow,
                    bootstrapLive is null ? "unavailable" : "local_worker"),
                Execution = bootstrapLive ?? new ProcessorExecutionStatus("owner_unavailable", null, null, null,
                    "observe_worker", null, null, 1)
            };
        }

        var workload = registration ?? throw new InvalidOperationException("The requested workload registration is unavailable.");
        await using var scope = scopes.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var identity = new WorkloadIdentity(workload.Name, tenant);
        provider.GetRequiredService<WorkloadContext>().Initialize(identity, workload.Name);
        workload.Descriptor.Bind(provider, identity, workload.Name);
        var pattern = workload.Descriptor.Pattern(provider);
        var checkpoint = await ObserveAsync(token =>
            workload.Descriptor.LoadCheckpoint(provider, workload.Processing, token), ct).ConfigureAwait(false);

        var reader = provider.GetService<IDomainEventProgressReader>() ??
                     provider.GetService<IDomainEventReader>() as IDomainEventProgressReader;
        EventStreamProgress? progress = null;
        string? sourceError = null;

        if (checkpoint.Error is null)
        {
            var cursor = checkpoint.Value.Cursor;
            progress = new EventStreamProgress(cursor, null, null, null, checkpoint.ObservedAt);

            if (reader is not null)
            {
                var source = await ObserveAsync(async token =>
                {
                    var observation = await reader.GetProgressAsync(pattern, cursor, token).ConfigureAwait(false);

                    if (observation.Position != cursor)
                        throw new InvalidOperationException("Source progress must preserve the supplied committed checkpoint.");

                    return observation;
                }, ct).ConfigureAwait(false);

                sourceError = source.Error;
                progress = source.Value ?? progress with { ObservedAt = source.ObservedAt };
            }
        }


        var live = runtime.Observe(identity);
        var now = _clock.GetUtcNow();
        var owner = new ProcessorOwnerStatus(live is null ? null : true, now,
            live is null ? "unavailable" : "local_worker");

        if (provider.GetService<IProcessorOwnerProbe>() is { } ownerProbe)
        {
            var sampled = await ObserveAsync(token => ownerProbe.ObserveAsync(identity, token), ct)
                .ConfigureAwait(false);
            owner = sampled.Value ?? new ProcessorOwnerStatus(null, sampled.ObservedAt, "provider", sampled.Error);
            // A local callback is useful only while the provider has not observed its withdrawal.
            live = owner.HasOwner == false ? null : runtime.Observe(identity);
        }


        var execution = Execution(workload.FailureAttemptLimit, live, owner, progress, checkpoint.Error, sourceError);
        return new ProcessorStatus(workload.Name, workload.Descriptor.Kind, tenant?.Value,
            pattern.ToString(), workload.ProjectionIdentity?.RebuildId, progress, sourceError)
        {
            CheckpointError = checkpoint.Error,
            CheckpointObservedAt = checkpoint.ObservedAt,
            Owner = owner,
            Execution = live is null ? execution : execution with
            {
                Admission = live.Admission,
                WorkerAdmission = live.WorkerAdmission,
                LastProgressAt = live.LastProgressAt,
                HoldsPermit = live.HoldsPermit
            }
        };
    }

    static ProcessorExecutionStatus Execution(
        int attemptLimit,
        ProcessorExecutionStatus? live,
        ProcessorOwnerStatus owner,
        EventStreamProgress? progress,
        string? checkpointError,
        string? sourceError
    )
    {
        if (owner.Error is { } ownerError)
        {
            return new ProcessorExecutionStatus("observation_unavailable", null, "owner", ownerError,
                "restore_dependency", null, null, attemptLimit);
        }

        if (live is not null && live.Phase != "idle")
        {
            return live;
        }

        if (owner.HasOwner is false)
        {
            return new ProcessorExecutionStatus("owner_unavailable", null, null, null, "restore_worker",
                null, null, attemptLimit);
        }

        if ((checkpointError ?? sourceError) is { } error)
        {
            return new ProcessorExecutionStatus("observation_unavailable", null,
                checkpointError is not null ? "checkpoint" : "source",
                error, "restore_dependency", null, null, attemptLimit);
        }

        return new ProcessorExecutionStatus(progress?.IsCaughtUp == true ? "caught_up" : live?.Phase ?? "unknown",
            live?.Since, null, null, progress?.IsCaughtUp == true ? "wait_for_source" : "observe_worker",
            null, null, attemptLimit);
    }

    async ValueTask<Observation<T>> ObserveAsync<T>(Func<CancellationToken, ValueTask<T>> read, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(ProcessorStatusTimeouts.Probe, _clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            var value = await read(deadline.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new Observation<T>(value, null, _clock.GetUtcNow());
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception exception)
        {
            var reason = exception is ProcessorFailureException { InnerException: { } inner }
                ? inner.GetType().Name : exception.GetType().Name;
            return new Observation<T>(default, timeout.IsCancellationRequested ? "Timeout" : reason, _clock.GetUtcNow());
        }
    }

    readonly record struct Observation<T>(T? Value, string? Error, DateTimeOffset ObservedAt);
}
