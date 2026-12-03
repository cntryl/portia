using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing;

/// <summary>A snapshot of source positions for registered processor identities.</summary>
/// <remarks>A fence establishes checkpoint progress through events present at capture. It does not
/// establish a cross-aggregate business outcome, or include events appended after capture.</remarks>
public sealed class TestProcessorFence
{
    readonly IServiceProvider _services;
    readonly Entry[] _entries;

    TestProcessorFence(IServiceProvider services, Entry[] entries)
    {
        _services = services;
        _entries = entries;
    }

    /// <summary>Captures the tail of each registered global and selected tenant workload.</summary>
    /// <param name="services">The host's root provider.</param>
    /// <param name="tenants">Tenant workload identities to include.</param>
    /// <param name="ct">Cancels capture.</param>
    /// <returns>A fence bound to the host and captured source positions.</returns>
    public static async ValueTask<TestProcessorFence> CaptureAsync(
        IServiceProvider services,
        IReadOnlyCollection<TenantId> tenants,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(tenants);
        var tenantList = tenants.Distinct().ToArray();
        var entries = new List<Entry>();

        foreach (var registration in services.GetServices<WorkloadRegistration>())
        {
            var identities = registration.Scope == WorkloadScope.Global
                ? new[] { new WorkloadIdentity(registration.Name) }
                : tenantList.Select(tenant => new WorkloadIdentity(registration.Name, tenant)).ToArray();

            foreach (var identity in identities)
            {
                await using var scope = services.CreateAsyncScope();
                var provider = scope.ServiceProvider;
                provider.GetRequiredService<WorkloadContext>().Initialize(identity, registration.Name);
                registration.Descriptor.Bind(provider, identity, registration.Name);
                var pattern = registration.Descriptor.Pattern(provider);
                var reader = provider.GetRequiredService<IDomainEventReader>();
                _ = reader as IDomainEventCursorComparer ?? throw new InvalidOperationException(
                    $"The source for processor '{registration.Name}' does not provide cursor ordering.");
                var target = await reader.GetTailCursorAsync(pattern, ct).ConfigureAwait(false);
                entries.Add(new Entry(registration, identity, pattern, target));
            }
        }

        if (entries.Count == 0)
            throw new InvalidOperationException(
                "The fence selects no processor identity; register a global workload or pass the tenants whose workloads it must wait for.");

        return new TestProcessorFence(services, [.. entries]);
    }

    /// <summary>Waits until every captured processor checkpoint reaches its source target.</summary>
    /// <param name="timeout">The maximum cooperative wait time.</param>
    /// <param name="pollInterval">The delay between observations.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <remarks>Checkpoint and diagnostic providers must honor cancellation. A fence is not proof
    /// that later choreography has resolved its authoritative business outcomes.</remarks>
    public async ValueTask WaitForAsync(TimeSpan timeout, TimeSpan pollInterval, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pollInterval, TimeSpan.Zero);
        using var deadline = new CancellationTokenSource(timeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var pending = "no processor observation";

        try
        {
            while (true)
            {
                var complete = true;

                foreach (var entry in _entries)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    var previousPending = pending;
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
                        entry.Registration.Processing, cancellation.Token).ConfigureAwait(false);
                    var reader = provider.GetRequiredService<IDomainEventReader>();
                    var comparer = reader as IDomainEventCursorComparer ?? throw new InvalidOperationException(
                        $"The source for processor '{entry.Registration.Name}' does not provide cursor ordering.");

                    var sourceTail = await reader.GetTailCursorAsync(pattern, cancellation.Token).ConfigureAwait(false);
                    var sourceContainsCheckpoint = comparer.Compare(pattern, sourceTail, checkpoint.Cursor) >= 0;
                    var sourceContainsTarget = comparer.Compare(pattern, sourceTail, entry.Target) >= 0;

                    if (sourceContainsCheckpoint && sourceContainsTarget &&
                        comparer.Compare(pattern, checkpoint.Cursor, entry.Target) >= 0)
                    {
                        pending = previousPending;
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
                            var observed = await owner.ObserveAsync(entry.Identity, cancellation.Token).ConfigureAwait(false);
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
                                entry.Registration.Processing.RebuildId), cancellation.Token).ConfigureAwait(false);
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

                if (complete)
                    return;

                await Task.Delay(pollInterval, cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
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
    /// <param name="tenants">Tenant workload identities to include.</param>
    /// <param name="ct">Cancels capture.</param>
    /// <returns>A fence bound to this host.</returns>
    public static ValueTask<TestProcessorFence> CaptureFenceAsync(
        this IServiceProvider services,
        IReadOnlyCollection<TenantId> tenants,
        CancellationToken ct = default
    ) =>
        TestProcessorFence.CaptureAsync(services, tenants, ct);
}
