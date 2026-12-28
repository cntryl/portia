using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing;

/// <summary>Bounds deterministic runs of registered test processors.</summary>
sealed class TestProcessorRunOptions
{
    /// <summary>
    ///     Gets or sets the maximum number of rounds over every selected workload. A round that does no
    ///     work completes the run, so the limit bounds processors that never settle, not tenant count.
    /// </summary>
    public int MaxRounds { get; set; } = 1_000;

    /// <summary>Gets or sets the maximum number of source events processed across all passes.</summary>
    public int MaxEvents { get; set; } = 100_000;

    /// <summary>Gets or sets the maximum run time for cooperative processors.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Reports the work performed before the processors became idle.</summary>
sealed class TestProcessorRunResult
{
    internal TestProcessorRunResult(int passes, int eventsProcessed, ProjectionCheckpoint lastCheckpoint)
    {
        Passes = passes;
        EventsProcessed = eventsProcessed;
        LastCheckpoint = lastCheckpoint;
    }

    /// <summary>Gets the number of individual processor passes.</summary>
    public int Passes { get; }

    /// <summary>Gets the number of source events processed across those passes.</summary>
    public int EventsProcessed { get; }

    internal ProjectionCheckpoint LastCheckpoint { get; }
}

/// <summary>Runs registered processors against the fixture's configured event source.</summary>
static class TestProcessorRunner
{
    /// <summary>Runs global workloads and the selected tenant workloads until a full round does no work.</summary>
    /// <param name="services">The application's root service provider, with hosted workers stopped.</param>
    /// <param name="tenants">Tenants whose workloads to include; global workloads are always included.</param>
    /// <param name="options">The pass, event, and time limits; defaults apply when omitted.</param>
    /// <param name="ct">Cancels processing.</param>
    /// <returns>The number of passes and events processed.</returns>
    /// <remarks>Processors must honor cancellation. This helper uses their actual checkpoints and propagates
    /// processing failures; it does not treat a failed result as a completed business outcome.</remarks>
    public static async ValueTask<TestProcessorRunResult> RunUntilIdleAsync(
        this IServiceProvider services,
        IReadOnlyCollection<TenantId>? tenants = null,
        TestProcessorRunOptions? options = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        var workloads = services.GetServices<WorkloadRegistration>();
        var registrations = workloads as IReadOnlyList<WorkloadRegistration> ?? workloads.ToArray();
        var tenantList = tenants is { Count: > 0 } ? tenants.Distinct().ToArray() : [];
        ct.ThrowIfCancellationRequested();

        if (registrations.Count == 0)
            throw new InvalidOperationException("RunUntilIdleAsync requires at least one registered workload.");

        if (tenantList.Length == 0 && registrations.Any(static registration => registration.Scope == WorkloadScope.PerTenant))
            throw new InvalidOperationException("RunUntilIdleAsync requires explicit tenants for tenant-scoped workloads.");

        foreach (var tenant in tenantList)
            ArgumentException.ThrowIfNullOrWhiteSpace(tenant.Value, nameof(tenants));

        var targets = new List<DrainTarget>(registrations.Count);

        foreach (var registration in registrations)
        {
            if (registration.Scope == WorkloadScope.Global)
            {
                targets.Add(new DrainTarget(registration, new WorkloadIdentity(registration.Name)));
                continue;
            }

            foreach (var tenant in tenantList)
                targets.Add(new DrainTarget(registration, new WorkloadIdentity(registration.Name, tenant)));
        }

        return await DrainAsync(services, targets, options ?? new TestProcessorRunOptions(), ct).ConfigureAwait(false);
    }

    internal static async ValueTask<ProjectionCheckpoint> RunProcessorUntilIdleAsync<TProcessor>(
        IServiceProvider services,
        TenantId? tenant,
        CancellationToken ct
    )
        where TProcessor : class
    {
        ct.ThrowIfCancellationRequested();
        var registration = services.GetServices<WorkloadRegistration>()
            .SingleOrDefault(static workload => workload.ComponentType == typeof(TProcessor))
            ?? throw new InvalidOperationException($"No workload is registered for processor '{typeof(TProcessor).Name}'.");

        if (registration.Scope == WorkloadScope.PerTenant && tenant is null)
            throw new ArgumentException($"Processor '{registration.Name}' requires a tenant.", nameof(tenant));

        if (registration.Scope == WorkloadScope.Global && tenant is not null)
            throw new ArgumentException($"Global processor '{registration.Name}' does not take a tenant.", nameof(tenant));

        if (tenant is { } selected)
            ArgumentException.ThrowIfNullOrWhiteSpace(selected.Value, nameof(tenant));

        var target = new DrainTarget(registration, new WorkloadIdentity(registration.Name, tenant));
        var result = await DrainAsync(services, [target], new TestProcessorRunOptions(), ct).ConfigureAwait(false);
        return result.LastCheckpoint;
    }

    static async ValueTask<TestProcessorRunResult> DrainAsync(
        IServiceProvider services,
        List<DrainTarget> targets,
        TestProcessorRunOptions options,
        CancellationToken ct
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxRounds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxEvents);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero);

        var passes = 0;
        var rounds = 0;
        var eventsProcessed = 0;
        var lastCheckpoint = ProjectionCheckpoint.Start;
        WorkloadIdentity? current = null;
        Exception? runnerError = null;
        using var timeout = new CancellationTokenSource(options.Timeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            while (true)
            {
                var worked = false;
                WorkloadIdentity? lastWorked = null;

                foreach (var target in targets)
                {
                    var registration = target.Registration;
                    var identity = target.Identity;
                    current = identity;
                    cancellation.Token.ThrowIfCancellationRequested();

                    await using var scope = services.CreateAsyncScope();
                    var provider = scope.ServiceProvider;
                    provider.GetRequiredService<WorkloadContext>().Initialize(identity, registration.Name);
                    registration.Descriptor.Bind(provider, identity, registration.Name);
                    var checkpoint = await registration.Descriptor.LoadCheckpoint(provider, target.Processing,
                        cancellation.Token).ConfigureAwait(false);
                    var remaining = options.MaxEvents - eventsProcessed;
                    lastCheckpoint = checkpoint;
                    passes++;

                    if (remaining == 0 && target.Processing.VersionOwner is null)
                    {
                        var pattern = registration.Descriptor.Pattern(provider);
                        var reader = provider.GetRequiredService<IDomainEventReader>();

                        await foreach (var _ in reader.ReadAsync(pattern, checkpoint.Cursor, cancellation.Token).ConfigureAwait(false))
                            throw runnerError = new InvalidOperationException($"Processor '{Describe(current)}' exceeded the event limit of {options.MaxEvents}.");

                        continue;
                    }

                    var processing = target.Processing;

                    if (remaining < processing.MaxEventsPerPass || processing.CheckIdle)
                    {
                        processing = processing with
                        {
                            MaxEventsPerPass = Math.Min(processing.MaxEventsPerPass, Math.Max(remaining, 1)),
                            CheckIdle = remaining == 0
                        };
                    }

                    var pass = await registration.Descriptor.RunPass(provider, processing, checkpoint, cancellation.Token)
                        .ConfigureAwait(false);

                    if (processing.CheckIdle && pass.ContinueImmediately)
                        throw runnerError = new InvalidOperationException($"Processor '{Describe(current)}' exceeded the event limit of {options.MaxEvents}.");

                    eventsProcessed += pass.EventsProcessed;
                    lastCheckpoint = pass.Checkpoint;

                    if (pass.EventsProcessed != 0 || pass.Checkpoint != checkpoint)
                    {
                        worked = true;
                        lastWorked = current;
                    }
                }

                if (!worked)
                    return new TestProcessorRunResult(passes, eventsProcessed, lastCheckpoint);

                if (++rounds >= options.MaxRounds)
                {
                    throw runnerError = new InvalidOperationException(
                        $"Processor '{Describe(lastWorked)}' did not become idle within {options.MaxRounds} rounds.");
                }
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Processor run timed out while executing '{Describe(current)}'.", ex);
        }
        catch (Exception ex) when (current is not null && ex is not ProcessorFailureException and not OperationCanceledException && !ReferenceEquals(ex, runnerError))
        {
            throw new InvalidOperationException($"Processor '{Describe(current)}' failed: {ex.Message}", ex);
        }
    }

    static string Describe(WorkloadIdentity? identity) => identity switch
    {
        null => "startup",
        { Tenant: { } tenant } => $"{identity.Name} (tenant {tenant.Value})",
        _ => $"{identity.Name} (global)"
    };

    sealed class DrainTarget(WorkloadRegistration registration, WorkloadIdentity identity)
    {
        internal WorkloadRegistration Registration { get; } = registration;
        internal WorkloadIdentity Identity { get; } = identity;
        internal ProjectionRunOptions Processing { get; } = registration.ProjectionIdentity?.Version is null
            ? registration.Processing
            : registration.Processing with { VersionOwner = new ProjectionVersionOwner() };
    }
}
