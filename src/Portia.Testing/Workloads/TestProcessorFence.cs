using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing;

/// <summary>A snapshot of source positions for registered processor identities.</summary>
/// <remarks>A fence establishes checkpoint progress through events present at capture. It does not
/// establish a cross-aggregate business outcome, or include events appended after capture.</remarks>
public sealed class TestProcessorFence
{
    readonly IServiceProvider _services;
    static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);
    readonly Entry[] _entries;

    TestProcessorFence(IServiceProvider services, Entry[] entries)
    {
        _services = services;
        _entries = entries;
    }

    /// <summary>Captures the tail of each registered global and selected tenant workload.</summary>
    /// <param name="services">The host's root provider.</param>
    /// <param name="tenants">Tenants whose workloads to include; global workloads are always included.</param>
    /// <param name="ct">Cancels capture.</param>
    /// <returns>A fence bound to the host and captured source positions.</returns>
    public static async ValueTask<TestProcessorFence> CaptureAsync(
        IServiceProvider services,
        IReadOnlyCollection<TenantId>? tenants = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        var tenantList = (tenants ?? []).Distinct().ToArray();
        var entries = new List<Entry>();

        foreach (var registration in services.GetServices<WorkloadRegistration>())
        {
            var identities = registration.Scope == WorkloadScope.Global
                ? new[] { new WorkloadIdentity(registration.Name) }
                : tenantList.Select(tenant => new WorkloadIdentity(registration.Name, tenant)).ToArray();

            foreach (var identity in identities)
                entries.Add(await CaptureEntryAsync(services, registration, identity, ct).ConfigureAwait(false));
        }

        if (entries.Count == 0)
        {
            throw new InvalidOperationException(
                "The fence selects no processor identity; register a global workload or pass the tenants whose workloads it must wait for.");
        }

        return new TestProcessorFence(services, [.. entries]);
    }

    /// <summary>Captures the source tail for exactly one registered processor identity.</summary>
    /// <param name="services">The root provider of the host that runs the workload.</param>
    /// <param name="identity">The workload name and tenant for per-tenant workloads.</param>
    /// <param name="ct">Cancels capture.</param>
    public static async ValueTask<TestProcessorFence> CaptureWorkloadAsync(
        IServiceProvider services,
        WorkloadIdentity identity,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(identity);
        var expectedScope = identity.Tenant is null ? WorkloadScope.Global : WorkloadScope.PerTenant;
        var registration = services.GetServices<WorkloadRegistration>()
            .SingleOrDefault(registration => registration.Name == identity.Name && registration.Scope == expectedScope)
            ?? throw new InvalidOperationException(
                $"Workload '{identity.Name}' with scope '{expectedScope}' is not registered on this host.");
        return new TestProcessorFence(services,
            [await CaptureEntryAsync(services, registration, identity, ct).ConfigureAwait(false)]);
    }

    /// <summary>Captures and waits for one workload with a single timeout for both operations.</summary>
    /// <param name="services">The root provider of the host that runs the workload.</param>
    /// <param name="identity">The workload to wait for.</param>
    /// <param name="timeout">The overall limit. Defaults to 30 seconds.</param>
    /// <param name="ct">Cancels the operation.</param>
    public static async ValueTask WaitForWorkloadAsync(
        IServiceProvider services,
        WorkloadIdentity identity,
        TimeSpan? timeout = null,
        CancellationToken ct = default
    )
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero);
        using var deadline = new CancellationTokenSource(limit);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        TestProcessorFence fence;

        try
        {
            fence = await CaptureWorkloadAsync(services, identity, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out capturing the source position for workload '{identity}'.", error);
        }

        await fence.WaitCoreAsync(ct, deadline.Token, cancellation.Token).ConfigureAwait(false);
    }

    static async ValueTask<Entry> CaptureEntryAsync(
        IServiceProvider services,
        WorkloadRegistration registration,
        WorkloadIdentity identity,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        provider.GetRequiredService<WorkloadContext>().Initialize(identity, registration.Name);
        registration.Descriptor.Bind(provider, identity, registration.Name);
        var pattern = registration.Descriptor.Pattern(provider);
        var reader = provider.GetRequiredService<IDomainEventReader>();
        _ = reader as IDomainEventCursorComparer ?? throw new InvalidOperationException(
            $"The source for processor '{registration.Name}' does not provide cursor ordering.");
        var target = await reader.GetTailCursorAsync(pattern, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new Entry(registration, identity, pattern, target);
    }

    /// <summary>Waits until every captured processor checkpoint reaches its source target.</summary>
    /// <param name="timeout">The maximum wait; defaults to 30 seconds.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <remarks>Checkpoint and diagnostic providers must honor cancellation. A fence is not proof
    /// that later choreography has resolved its authoritative business outcomes.</remarks>
    public async ValueTask WaitForAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero);
        using var deadline = new CancellationTokenSource(limit);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        await WaitCoreAsync(ct, deadline.Token, cancellation.Token).ConfigureAwait(false);
    }

    async ValueTask WaitCoreAsync(CancellationToken caller, CancellationToken deadline, CancellationToken ct)
    {
        var pending = $"processor='{_entries[0].Identity}', checkpoint='unknown'";
        var pendingIdentity = _entries[0].Identity;

        try
        {
            while (true)
            {
                var complete = true;

                foreach (var entry in _entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var previousPending = pending;
                    var previousPendingIdentity = pendingIdentity;
                    pendingIdentity = entry.Identity;
                    var tenant = entry.Identity.Tenant?.Value ?? "global";
                    pending = $"processor='{entry.Registration.Name}', tenant='{tenant}', source='{entry.Pattern}', " +
                              "checkpoint='unknown', owner='unknown', failure='unknown'";
                    await using var scope = _services.CreateAsyncScope();
                    var provider = scope.ServiceProvider;
                    provider.GetRequiredService<WorkloadContext>().Initialize(entry.Identity, entry.Registration.Name);
                    entry.Registration.Descriptor.Bind(provider, entry.Identity, entry.Registration.Name);
                    var pattern = entry.Registration.Descriptor.Pattern(provider);

                    if (pattern != entry.Pattern)
                        throw new InvalidOperationException($"Processor '{entry.Registration.Name}' changed its source pattern after capture.");

                    var checkpoint = await entry.Registration.Descriptor.LoadCheckpoint(provider,
                        entry.Registration.Processing, ct).ConfigureAwait(false);
                    var reader = provider.GetRequiredService<IDomainEventReader>();
                    var comparer = reader as IDomainEventCursorComparer ?? throw new InvalidOperationException(
                        $"The source for processor '{entry.Registration.Name}' does not provide cursor ordering.");

                    var sourceTail = await reader.GetTailCursorAsync(pattern, ct).ConfigureAwait(false);
                    var sourceContainsCheckpoint = comparer.Compare(pattern, sourceTail, checkpoint.Cursor) >= 0;
                    var sourceContainsTarget = comparer.Compare(pattern, sourceTail, entry.Target) >= 0;

                    if (sourceContainsCheckpoint && sourceContainsTarget &&
                        comparer.Compare(pattern, checkpoint.Cursor, entry.Target) >= 0)
                    {
                        pending = previousPending;
                        pendingIdentity = previousPendingIdentity;
                        continue;
                    }

                    complete = false;
                    pending = $"processor='{entry.Registration.Name}', tenant='{tenant}', source='{pattern}', " +
                              $"checkpoint='{checkpoint.Cursor.Value ?? "start"}', target='{entry.Target.Value ?? "start"}', " +
                              $"sourceTail='{sourceTail.Value ?? "start"}', owner='unknown', failure='unknown'";
                    var ownerEvidence = "unknown";
                    var failureEvidence = "unknown";

                    try
                    {
                        if (provider.GetService<IProcessorOwnerProbe>() is { } owner)
                        {
                            var observed = await owner.ObserveAsync(entry.Identity, ct).ConfigureAwait(false);
                            ownerEvidence = observed.Error ?? observed.HasOwner?.ToString() ?? "unknown";
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        ownerEvidence = $"unavailable ({ex.GetType().Name})";
                    }

                    try
                    {
                        if (provider.GetService<IOperationalStore>() is { } journal)
                        {
                            var state = await journal.ReadAsync(new OperationalTarget(entry.Registration.Name,
                                pattern.ToString(), new OperationalScope(entry.Identity.Tenant?.Value),
                                entry.Registration.ProjectionIdentity?.RebuildId), ct).ConfigureAwait(false);
                            failureEvidence = state?.Attempts.LastOrDefault(attempt => attempt.FailureKind is not null)?.FailureKind
                                              ?? "unknown";
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failureEvidence = $"unavailable ({ex.GetType().Name})";
                    }

                    pending = $"processor='{entry.Registration.Name}', tenant='{tenant}', source='{pattern}', " +
                              $"checkpoint='{checkpoint.Cursor.Value ?? "start"}', target='{entry.Target.Value ?? "start"}', " +
                              $"sourceTail='{sourceTail.Value ?? "start"}', " +
                              $"owner='{ownerEvidence}', failure='{failureEvidence}'";
                }

                ct.ThrowIfCancellationRequested();

                if (complete)
                    return;


                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (!caller.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            if (_services.GetService<ProcessorRuntimeStatusRegistry>()?.Observe(pendingIdentity) is { } execution)
            {
                pending += $", phase='{execution.Phase}', stage='{execution.Stage ?? "unknown"}', holdsPermit={execution.HoldsPermit}";

                if (execution.WorkerAdmission is { } worker)
                    pending += $", workerInFlight={worker.InFlight}, workerQueued={worker.Queued}, workerTarget={worker.Target}";
            }

            throw new TimeoutException($"Processor fence timed out: {pending}.", ex);
        }
    }

    sealed record Entry(WorkloadRegistration Registration, WorkloadIdentity Identity,
        EventStreamPattern Pattern, EventCursor Target);
}

/// <summary>Captures fences from a host service provider.</summary>
public static class TestProcessorFenceExtensions
{
    /// <summary>Captures source positions for registered global and selected tenant workloads.</summary>
    /// <param name="services">The host's root provider.</param>
    /// <param name="tenants">Tenants whose workloads to include; global workloads are always included.</param>
    /// <param name="ct">Cancels capture.</param>
    /// <returns>A fence bound to this host.</returns>
    public static ValueTask<TestProcessorFence> CaptureFenceAsync(
        this IServiceProvider services,
        IReadOnlyCollection<TenantId>? tenants = null,
        CancellationToken ct = default
    ) =>
        TestProcessorFence.CaptureAsync(services, tenants, ct);
}
