using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia.Testing;

/// <summary>
///     Runs a reactor over given events through Portia's real runner and records the requests it sends.
///     Every no-result request succeeds unless scripted with <see cref="RespondTo{TRequest}" />.
/// </summary>
/// <remarks>
///     The bus records and answers from the script. Exercise the receiving request's authorization and
///     handling with <see cref="ApplicationFixture" />.
/// </remarks>
public sealed class ReactorScenario
{
    readonly ScenarioHistory _history;
    readonly ScenarioRequestBus _requests = new();

    /// <summary>Creates a scenario for a global processor.</summary>
    public ReactorScenario() => _history = new ScenarioHistory();

    /// <summary>Creates a scenario for a specific tenant's streams.</summary>
    /// <param name="tenant">The tenant to bind tenant-scoped reactors to.</param>
    public ReactorScenario(TenantId tenant) => _history = new ScenarioHistory(tenant);

    internal IRequestBus Requests => _requests;

    /// <summary>Gets every request the reactor sent, in order.</summary>
    public IReadOnlyList<IRequestBase> SentRequests => _requests.Sent;

    /// <summary>Gets each request and its dispatch context as sent by the reactor, in order.</summary>
    public IReadOnlyList<ReactorScenarioDispatch> SentDispatches => _requests.Dispatches;

    /// <summary>
    ///     Adds events for the reactor to receive. Events without metadata are attached to one scenario aggregate and
    ///     numbered in order; events that already carry metadata are delivered as seeded.
    /// </summary>
    /// <param name="events">The triggering events, in delivery order.</param>
    /// <returns>This scenario.</returns>
    public ReactorScenario Given(params DomainEvent[] events)
    {
        _history.Add(events);
        return this;
    }

    /// <summary>Adds committed records on their original streams in the supplied order.</summary>
    /// <param name="records">Records whose streams must match the bound reactor pattern.</param>
    /// <returns>This scenario.</returns>
    /// <remarks>The isolated scenario store creates its own offsets and cursors.</remarks>
    public ReactorScenario GivenRecords(params DomainEventRecord[] records)
    {
        _history.AddRecords(records);
        return this;
    }

    /// <summary>Adds events numbered in order for the specified aggregate.</summary>
    /// <param name="aggregateId">The aggregate the events belong to.</param>
    /// <param name="events">The events, in delivery order.</param>
    /// <returns>This scenario.</returns>
    public ReactorScenario Given(Uuid aggregateId, params DomainEvent[] events)
    {
        _history.Add(aggregateId, events);
        return this;
    }

    /// <summary>
    ///     Adds events for the reactor to receive on a chosen stream resource, for a reactor that reads the
    ///     resource of the stream an event came from. The realm and area still come from the reactor's pattern, so
    ///     the same call serves a single-realm and a tenant-scoped reactor. Events without metadata are attached to
    ///     one scenario aggregate per resource and numbered in order.
    /// </summary>
    /// <param name="resource">The resource segment of the stream the events are delivered from.</param>
    /// <param name="events">The events, in delivery order.</param>
    /// <returns>This scenario.</returns>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is not a valid stream segment.</exception>
    public ReactorScenario Given(string resource, params DomainEvent[] events)
    {
        _history.Add(resource, events);
        return this;
    }

    /// <summary>Scripts the result every later <typeparamref name="TRequest" /> the reactor sends receives.</summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <param name="result">The result to return.</param>
    /// <returns>This scenario.</returns>
    /// <exception cref="ArgumentException"><typeparamref name="TRequest" /> is not a concrete request type.</exception>
    public ReactorScenario RespondTo<TRequest>(Result result) where TRequest : IRequest
    {
        _requests.Script(Concrete<TRequest>(), result);
        return this;
    }

    /// <summary>Scripts the result returned whenever the reactor sends a result-bearing request of this type.</summary>
    /// <typeparam name="TRequest">The concrete request type the response answers.</typeparam>
    /// <typeparam name="TOut">The result the request produces.</typeparam>
    /// <param name="result">The result to return, successful or failed.</param>
    /// <returns>This scenario, for chaining.</returns>
    /// <remarks>An exact script takes precedence over a default for the result type.</remarks>
    public ReactorScenario RespondTo<TRequest, TOut>(Result<TOut> result) where TRequest : IRequest<TOut>
    {
        _requests.Script(Concrete<TRequest>(), result);
        return this;
    }

    /// <summary>Scripts a fallback for result-bearing requests with the specified result type.</summary>
    /// <typeparam name="TOut">The result type.</typeparam>
    /// <param name="result">The result to return, successful or failed.</param>
    /// <returns>This scenario.</returns>
    public ReactorScenario RespondByDefault<TOut>(Result<TOut> result)
    {
        _requests.ScriptDefault(result);
        return this;
    }

    /// <summary>Scripts the items yielded whenever the reactor sends a stream request of this type.</summary>
    /// <typeparam name="TRequest">The concrete request type the response answers.</typeparam>
    /// <typeparam name="TOut">The item the stream yields.</typeparam>
    /// <param name="items">The items to yield, in order.</param>
    /// <returns>This scenario, for chaining.</returns>
    public ReactorScenario RespondToStream<TRequest, TOut>(params TOut[] items) where TRequest : IStreamRequest<TOut>
    {
        ArgumentNullException.ThrowIfNull(items);
        _requests.Script(Concrete<TRequest>(), items.ToArray());
        return this;
    }

    static Type Concrete<TRequest>() => typeof(TRequest).IsAbstract || typeof(TRequest).IsInterface
        ? throw new ArgumentException(
            $"Responses match the request's exact type; '{typeof(TRequest).Name}' is not a concrete request type.",
            nameof(TRequest))
        : typeof(TRequest);

    /// <summary>Runs a registered reactor with a recording request bus and isolated progress.</summary>
    /// <typeparam name="T">The application reactor or typed handler.</typeparam>
    /// <param name="configure">Registers the application reactor and its dependencies.</param>
    /// <param name="ct">A token that can cancel the run.</param>
    /// <returns>A task that completes once every given event has been delivered.</returns>
    public async Task RunAsync<T>(Action<PortiaBuilder> configure, CancellationToken ct = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(configure);
        ct.ThrowIfCancellationRequested();
        var checkpoints = new InMemoryProjectionCheckpointStore();
        await using var fixture = new ApplicationFixture(builder =>
        {
            configure(builder);
            builder.Services.RemoveAll<IRequestBus>();
            builder.Services.RemoveAll<IProjectionCheckpointStore>();
            _ = builder.Services.AddSingleton(Requests);
            _ = builder.Services.AddSingleton<IProjectionCheckpointStore>(checkpoints);
        });
        var services = fixture.Services;
        var registration = services.GetServices<WorkloadRegistration>()
            .SingleOrDefault(candidate => candidate.ComponentType == typeof(T));

        if (registration?.Descriptor is not ReactorRegistration descriptor)
            throw new InvalidOperationException($"Register {typeof(T).Name} with AddReactor before running this scenario.");

        _history.Bind(services, registration);
        await RunCoreAsync(descriptor.Resolve(services), checkpoints, ct, registration.Processing).ConfigureAwait(false);
    }

    internal Task RunAsync(Reactor reactor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reactor);
        return RunCoreAsync(reactor, reactor.Checkpoints, ct);
    }

    async Task RunCoreAsync(
        Reactor reactor,
        IProjectionCheckpointStore checkpoints,
        CancellationToken ct,
        ProjectionRunOptions? options = null
    )
    {
        ct.ThrowIfCancellationRequested();

        if (reactor.Pattern.IsTenantTemplate)
            reactor.BindWorkload(_history.Workload(reactor.Name), null);

        // The run is consumed only once composition and tenant binding succeeded.
        _history.BeginRun();
        var store = await _history.ToStoreAsync(reactor.Pattern, ct).ConfigureAwait(false);
        var runner = new ReactorRunner(store);
        var checkpoint = await checkpoints.LoadAsync(new CheckpointIdentity(reactor.Name, reactor.Pattern), ct).ConfigureAwait(false);

        if (checkpoint != ProjectionCheckpoint.Start)
            throw new InvalidOperationException($"Reactor '{reactor.Name}' has existing progress. Supply fresh checkpoints for synthetic history.");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var pass = await runner.ExecutePassAsync(null, reactor, checkpoint, options ?? ProjectionRunOptions.Default,
                    checkpoints, ct)
                .ConfigureAwait(false);
            checkpoint = pass.Checkpoint;

            if (!pass.ContinueImmediately)
                return;
        }
    }
}
