using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing;

/// <summary>Bounds deterministic runs of registered in-memory processors.</summary>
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
    internal TestProcessorRunResult(int passes, int eventsProcessed)
    {
        Passes = passes;
        EventsProcessed = eventsProcessed;
    }

    /// <summary>Gets the number of individual processor passes.</summary>
    public int Passes { get; }

    /// <summary>Gets the number of source events processed across those passes.</summary>
    public int EventsProcessed { get; }
}

/// <summary>Runs registered processors against an in-memory event store.</summary>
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
        options ??= new TestProcessorRunOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxRounds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxEvents);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero);
        var registrations = services.GetServices<WorkloadRegistration>().ToArray();
        var tenantList = (tenants ?? []).Distinct().ToArray();
        ct.ThrowIfCancellationRequested();

        if (registrations.Length == 0)
            throw new InvalidOperationException("RunUntilIdleAsync requires at least one registered workload.");

        if (tenantList.Length == 0 && registrations.Any(static registration => registration.Scope == WorkloadScope.PerTenant))
            throw new InvalidOperationException("RunUntilIdleAsync requires explicit tenants for tenant-scoped workloads.");

        foreach (var tenant in tenantList)
            ArgumentException.ThrowIfNullOrWhiteSpace(tenant.Value, nameof(tenants));

        var passes = 0;
        var rounds = 0;
        var eventsProcessed = 0;
        string? current = null;
        Exception? runnerError = null;
        using var timeout = new CancellationTokenSource(options.Timeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            while (true)
            {
                var worked = false;
                string? lastWorked = null;

                foreach (var registration in registrations)
                {
                    var identities = registration.Scope == WorkloadScope.Global
                        ? new[] { new WorkloadIdentity(registration.Name) }
                        : tenantList.Select(tenant => new WorkloadIdentity(registration.Name, tenant)).ToArray();

                    foreach (var identity in identities)
                    {
                        current = identity.Tenant is { } tenant
                            ? $"{registration.Name} (tenant {tenant.Value})"
                            : $"{registration.Name} (global)";
                        cancellation.Token.ThrowIfCancellationRequested();

                        await using var scope = services.CreateAsyncScope();
                        var provider = scope.ServiceProvider;
                        var reader = provider.GetRequiredService<IDomainEventReader>();

                        if (reader is not InMemoryEventStore)
                            throw runnerError = new InvalidOperationException("RunUntilIdleAsync requires an InMemoryEventStore as the event reader.");

                        provider.GetRequiredService<WorkloadContext>().Initialize(identity, registration.Name);
                        registration.Descriptor.Bind(provider, identity, registration.Name);
                        var pattern = registration.Descriptor.Pattern(provider);
                        var checkpoint = await registration.Descriptor.LoadCheckpoint(provider, registration.Processing,
                            cancellation.Token).ConfigureAwait(false);
                        var remaining = options.MaxEvents - eventsProcessed;
                        passes++;

                        if (remaining == 0)
                        {
                            await foreach (var _ in reader.ReadAsync(pattern, checkpoint.Cursor, cancellation.Token).ConfigureAwait(false))
                                throw runnerError = new InvalidOperationException($"Processor '{current}' exceeded the event limit of {options.MaxEvents}.");

                            continue;
                        }

                        var processing = registration.Processing with
                        {
                            MaxEventsPerPass = Math.Min(registration.Processing.MaxEventsPerPass, remaining)
                        };
                        var pass = await registration.Descriptor.RunPass(provider, processing, checkpoint, cancellation.Token)
                            .ConfigureAwait(false);
                        eventsProcessed += pass.EventsProcessed;

                        if (pass.EventsProcessed != 0 || pass.Checkpoint != checkpoint)
                        {
                            worked = true;
                            lastWorked = current;
                        }
                    }
                }

                if (!worked)
                    return new TestProcessorRunResult(passes, eventsProcessed);

                if (++rounds >= options.MaxRounds)
                {
                    throw runnerError = new InvalidOperationException(
                        $"Processor '{lastWorked}' did not become idle within {options.MaxRounds} rounds.");
                }
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Processor run timed out while executing '{current ?? "startup"}'.", ex);
        }
        catch (Exception ex) when (current is not null && ex is not ProcessorFailureException and not OperationCanceledException && !ReferenceEquals(ex, runnerError))
        {
            throw new InvalidOperationException($"Processor '{current}' failed: {ex.Message}", ex);
        }
    }
}
