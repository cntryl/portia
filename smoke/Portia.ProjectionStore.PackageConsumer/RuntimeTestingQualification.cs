using System.Text.Json;
using Cntryl.Portia;
using Cntryl.Portia.Testing;
using Microsoft.Extensions.DependencyInjection;

static class RuntimeTestingQualification
{
    internal static async Task RunAsync()
    {
        if (JsonSerializer.IsReflectionEnabledByDefault)
            throw new InvalidOperationException("JSON reflection must be disabled for this consumer.");

        var fieldRejected = false;

        try
        {
            EventAssert.Equal(new FieldPayload(1) { Count = 2 }, new FieldPayload(1) { Count = 3 });
        }
        catch (InvalidOperationException error) when (error.Message.Contains("Count", StringComparison.Ordinal))
        {
            fieldRejected = true;
        }

        if (!fieldRejected)
            throw new InvalidOperationException("A public payload field mismatch was missed.");

        var id = Uuid.CreateVersion4();
        var failure = new InvalidOperationException("Replay failed after mutation.");
        var damaged = new ReplayProbeAggregate(id, failure);
        var replayRejected = false;

        try
        {
            _ = new AggregateScenario<ReplayProbeAggregate>(damaged).Given(new ConformanceEvent(1));
        }
        catch (InvalidOperationException error) when (ReferenceEquals(error, failure)) { replayRejected = true; }

        if (!replayRejected)
            throw new InvalidOperationException("Replay did not preserve its original exception.");

        if (damaged.Applied != 1)
            throw new InvalidOperationException("Replay mutation was not exercised.");

        await ExpectDiscardAsync(() => { damaged.Emit(); return Task.CompletedTask; });
        await ExpectDiscardAsync(() => { damaged.Audit(); return Task.CompletedTask; });
        var services = new ServiceCollection();
        _ = services.AddSingleton<IEventStore>(new InMemoryEventStore());
        _ = services.AddPortia();
        await using (var provider = services.BuildServiceProvider())
        await using (var scope = provider.CreateAsyncScope())
        {
            await ExpectDiscardAsync(() => scope.ServiceProvider.GetRequiredService<IAggregateReader>()
                .HydrateAsync(damaged).AsTask());
            await ExpectDiscardAsync(() => scope.ServiceProvider.GetRequiredService<IAggregateWriter>()
                .SaveAsync(damaged, new RequestDispatchContext(RequestActor.System)).AsTask());
        }
        var fresh = new ReplayProbeAggregate(id);
        _ = new AggregateScenario<ReplayProbeAggregate>(fresh).Given(new ConformanceEvent(1));

        if (fresh.Applied != 1 || fresh.Version != 1)
            throw new InvalidOperationException("Fresh aggregate recovery failed.");


        var events = Enumerable.Range(1, 4097).Select(index => (DomainEvent)new ConformanceEvent((ulong)index)).ToArray();
        var projected = new ProbeCount();
        var projection = new ProjectorScenario().Given(id, events);
        await projection.RunAsync<ProbeProjector>(builder =>
        {
            builder.Services.AddSingleton(projected);
            builder.AddProjectionStore<IProbeProjection, ProbeProjection>("probe")
                .AddProjector<ProbeProjector>("probe", ProbeProjector.Source);
        });

        if (projected.Value != 4097)
            throw new InvalidOperationException("Projector scenario did not drain its history.");

        var reactions = new ReactorScenario().Given(id,
            Enumerable.Range(1, 4097).Select(index => (DomainEvent)new ConformanceEvent((ulong)index)).ToArray());
        var reacted = new ProbeCount();
        await reactions.RunAsync<ProbeReactor>(builder =>
        {
            builder.Services.AddSingleton(reacted);
            builder.AddReactor<ProbeReactor>("probe", ProbeReactor.Source);
        });

        if (reacted.Value != 4097)
            throw new InvalidOperationException("Reactor scenario did not drain its history.");

        await EventStoreConformance.VerifyAsync(new StoreProbe());
    }

    static async Task ExpectDiscardAsync(Func<Task> operation)
    {
        try
        { await operation(); }
        catch (InvalidOperationException error) when (error.Message.Contains("discarded", StringComparison.Ordinal)) { return; }

        throw new InvalidOperationException("A damaged aggregate operation was accepted.");
    }

    sealed record FieldPayload(int Id) : DomainEvent { public int Count; }

    sealed class ReplayProbeAggregate : Aggregate
    {
        public ReplayProbeAggregate(Uuid id, Exception? failure = null)
            : base(id, new EventStreamAddress("package", "replay", id.ToString()))
        {
            // The probe throws on purpose to qualify how a damaged replay is discarded.
#pragma warning disable PORTIA108
            On<ConformanceEvent>(_ =>
            {
                Applied++;

                if (failure is not null)
                    throw failure;
            });
#pragma warning restore PORTIA108
        }

        public int Applied { get; private set; }
        public void Emit() => RaiseEvent(new ConformanceEvent(1));
        public void Audit() => AuditEvent(new ConformanceEvent(0));
    }

    internal sealed class ProbeCount
    {
        public int Value { get; set; }
    }

    internal interface IProbeProjection;

    internal sealed class ProbeProjection : InMemoryProjectionStore, IProbeProjection;

    internal sealed class ProbeProjector(IProbeProjection projection, ProbeCount count) : IBatchProjectorHandler<ConformanceEvent>
    {
        public IProbeProjection Projection { get; } = projection;

        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("package", "scenario");

        public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<ConformanceEvent>> contexts, CancellationToken ct)
        { count.Value += contexts.Count; return ValueTask.FromResult(Result.Success); }
    }

    internal sealed class ProbeReactor(ProbeCount count) : IBatchReactorHandler<ConformanceEvent>
    {
        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("package", "scenario");

        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<ConformanceEvent>> contexts, CancellationToken ct)
        { count.Value += contexts.Count; return ValueTask.FromResult(Result.Success); }
    }

    sealed class StoreProbe : IEventStoreConformanceProbe
    {
        InMemoryEventStore _store = new();
        public string Realm => "package-conformance";
        public string Area => "events";
        public ValueTask ResetAsync(CancellationToken ct = default) { _store = new(); return ValueTask.CompletedTask; }
        public ValueTask<IEventStore> OpenAsync(CancellationToken ct = default) => ValueTask.FromResult<IEventStore>(_store);
    }
}
