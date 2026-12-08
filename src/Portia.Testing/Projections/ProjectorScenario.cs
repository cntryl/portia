using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia.Testing;

/// <summary>
///     Runs a projector over given events through Portia's real runner. Use an application test
///     repository based on <see cref="InMemoryProjectionStore" /> and assert on its read model.
/// </summary>
public sealed class ProjectorScenario
{
    readonly ScenarioHistory _history;
    readonly InMemoryProjectionStore _store = new();

    /// <summary>Creates a scenario for a global processor.</summary>
    public ProjectorScenario() => _history = new ScenarioHistory();

    /// <summary>Creates a scenario for a specific tenant's streams.</summary>
    /// <param name="tenant">The tenant to bind tenant-scoped projectors to.</param>
    public ProjectorScenario(TenantId tenant) => _history = new ScenarioHistory(tenant);

    internal IProjectionStore Store => _store;

    /// <summary>
    ///     Adds events for the projector to receive. Events without metadata are attached to one scenario aggregate
    ///     and numbered in order; events that already carry metadata are delivered as seeded.
    /// </summary>
    /// <param name="events">The events, in delivery order.</param>
    /// <returns>This scenario.</returns>
    public ProjectorScenario Given(params DomainEvent[] events)
    {
        _history.Add(events);
        return this;
    }

    /// <summary>Adds committed records on their original streams in the supplied order.</summary>
    /// <param name="records">Records whose streams must match the bound projector pattern.</param>
    /// <returns>This scenario.</returns>
    /// <remarks>The isolated scenario store creates its own offsets and cursors.</remarks>
    public ProjectorScenario GivenRecords(params DomainEventRecord[] records)
    {
        _history.AddRecords(records);
        return this;
    }

    /// <summary>Adds events numbered in order for the specified aggregate.</summary>
    /// <param name="aggregateId">The aggregate the events belong to.</param>
    /// <param name="events">The events, in delivery order.</param>
    /// <returns>This scenario.</returns>
    public ProjectorScenario Given(Uuid aggregateId, params DomainEvent[] events)
    {
        _history.Add(aggregateId, events);
        return this;
    }

    /// <summary>
    ///     Adds events for the projector to receive on a chosen stream resource, for a projector that reads the
    ///     resource of the stream an event came from. The realm and area still come from the projector's pattern, so
    ///     the same call serves a single-realm and a tenant-scoped projector. Events without metadata are attached to
    ///     one scenario aggregate per resource and numbered in order.
    /// </summary>
    /// <param name="resource">The resource segment of the stream the events are delivered from.</param>
    /// <param name="events">The events, in delivery order.</param>
    /// <returns>This scenario.</returns>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is not a valid stream segment.</exception>
    public ProjectorScenario Given(string resource, params DomainEvent[] events)
    {
        _history.Add(resource, events);
        return this;
    }

    /// <summary>Processes the given events using the application's registration and an isolated event store.</summary>
    /// <typeparam name="T">The application projector type.</typeparam>
    /// <param name="configure">Registers the application projector and its dependencies.</param>
    /// <param name="ct">A token that can cancel the run.</param>
    /// <returns>A task that completes when the projected data is committed.</returns>
    public async Task RunAsync<T>(Action<PortiaBuilder> configure, CancellationToken ct = default)
        where T : class, IProjector
    {
        ArgumentNullException.ThrowIfNull(configure);
        ct.ThrowIfCancellationRequested();
        var store = new InMemoryEventStore();
        await using var fixture = new ApplicationFixture(builder =>
        {
            configure(builder);
            builder.Services.RemoveAll<IEventStore>();
            builder.Services.RemoveAll<IDomainEventReader>();
            builder.Services.RemoveAll<IDomainEventWriter>();
            _ = builder.Services.AddSingleton<IEventStore>(store);
            _ = builder.Services.AddSingleton<IDomainEventReader>(store);
            _ = builder.Services.AddSingleton<IDomainEventWriter>(store);
        });
        var services = fixture.Services;
        var registration = services.GetServices<WorkloadRegistration>()
            .SingleOrDefault(candidate => candidate.ComponentType == typeof(T));

        if (registration?.Descriptor is not ProjectorRegistration descriptor)
            throw new InvalidOperationException($"Register {typeof(T).Name} with AddProjector before running this scenario.");

        _history.Bind(services, registration);
        await RunCoreAsync(descriptor.Resolve(services), registration.Processing, store, ct).ConfigureAwait(false);
    }

    internal async Task RunAsync(Projector projector, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(projector);
        ct.ThrowIfCancellationRequested();

        if (projector.Pattern.IsTenantTemplate)
            projector.BindWorkload(_history.Workload(projector.Name), null);

        await RunCoreAsync(projector, null, new InMemoryEventStore(), ct).ConfigureAwait(false);
    }

    // The run is consumed only once composition and tenant binding succeeded.
    async Task RunCoreAsync(
        Projector projector,
        ProjectionRunOptions? options,
        InMemoryEventStore store,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        options?.Validate();

        projector.ValidateStore();
        _history.BeginRun();
        var identity = projector.Identity;
        var checkpoint = await projector.Store.LoadCheckpointAsync(identity, ct).ConfigureAwait(false);

        if (checkpoint != ProjectionCheckpoint.Start)
            throw new InvalidOperationException($"Projector '{projector.Name}' has existing progress. Use a fresh repository for synthetic history.");

        await _history.SeedAsync(store, projector.Pattern, ct).ConfigureAwait(false);
        var runner = new ProjectorRunner(store);

        if (identity.Version is not null)
            options = (options ?? ProjectionRunOptions.Default) with { VersionOwner = new ProjectionVersionOwner() };


        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var pass = await runner.RunPassAsync(null, projector, checkpoint, options, ct).ConfigureAwait(false);
            checkpoint = pass.Checkpoint;

            if (!pass.ContinueImmediately)
                return;
        }
    }
}
