// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112

namespace Cntryl.Portia;

public sealed class BatchDispatchTests
{
    [Fact]
    public async Task ShouldPreserveOrderAndCausalContextsGivenGeneratedBatchesWithDerivedHandlers()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        DomainEvent[] events = [new Root(1), new Root(2), new Child(3), new Root(4)];

        for (var i = 0; i < events.Length; i++)
            _ = DomainEventSeed.Attach(events[i], id, (ulong)i + 1);

        await store.AppendAsync(new EventStreamAddress("batch", "events", id.ToString()), 0, events,
            TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var repository = new Repository { Events = events, Token = cancellation.Token };
        var source = EventStreamPattern.ForPattern("batch");
        var projector = TestProcessors.Projector(new BatchProjector(repository), repository, source, "Projector");
        var reactor = TestProcessors.Reactor(new Reaction(repository), repository, source, "Reaction");

        // Act
        _ = await new ProjectorRunner(store).RunAsync(projector, ProjectionCheckpoint.Start,
            new ProjectionRunOptions { RebuildId = "new" }, cancellation.Token);
        _ = await new ReactorRunner(store).RunAsync(reactor, ProjectionCheckpoint.Start, ct: cancellation.Token);

        // Assert
        Assert.Equal("root:1,2|child:3|root:4|root:1,2|child:3|root:4", string.Join("|", repository.Calls));
        Assert.Equal(4, repository.Projections.Count);
        Assert.Equal(4, repository.Projections.Distinct().Count());
        Assert.All(repository.Projections, c => Assert.Same(repository.Projections[0].Batch, c.Batch));
        Assert.All(repository.Projections, c => Assert.Same(c.Batch.Identity, c.Identity));
        Assert.Equal(events.Select(e => e.Metadata.EventId), repository.Reactions.Select(c => c.CauseId));
        Assert.Equal(4, repository.Reactions.Select(c => c.CreateEffectId("receipt")).Distinct().Count());
        Assert.Equal(4, repository.Reactions.Select(c => c.ExecutionId).Distinct().Count());
        Assert.All(repository.Reactions, c => Assert.True(RequestActor.IsSystem(c.Actor)));
    }

    [Discriminator("batch-dispatch-root", 1)]
    public record Root(int Amount) : DomainEvent;

    [Discriminator("batch-dispatch-child", 1)]
    public sealed record Child(int Amount) : Root(Amount);

    internal sealed class Repository : IProjectionStore, IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        readonly InMemoryProjectionCheckpointStore _checkpoints = new();
        public List<string> Calls { get; } = [];
        public List<IReactorContext> Reactions { get; } = [];
        public List<IProjectorContext<Root>> Projections { get; } = [];
        public DomainEvent[] Events { get; init; } = [];
        public CancellationToken Token { get; init; }

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity id, CancellationToken ct = default) =>
            ValueTask.FromResult(ProjectionCheckpoint.Start);

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity id, CancellationToken ct = default) =>
            _checkpoints.LoadAsync(id, ct);

        public ValueTask SaveAsync(CheckpointIdentity id, ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
            _checkpoints.SaveAsync(id, checkpoint, ct);

        public ValueTask SaveAsync(
            CheckpointIdentity id,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        ) => ((IConditionalProjectionCheckpointStore)_checkpoints).SaveAsync(id, expected, checkpoint, ct);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
            ValueTask.FromResult<IProjectionBatch>(new Batch());

        sealed class Batch : IProjectionBatch
        {
            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
                ValueTask.CompletedTask;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    internal sealed class BatchProjector(Repository repository)
        : IBatchProjectorHandler<Root>, IBatchProjectorHandler<Child>
    {
        public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<Root>> contexts, CancellationToken ct)
        {
            if (contexts.Any(c => !c.IsRebuild) || ct != repository.Token
                || contexts.Any(c => !ReferenceEquals(c.Trigger, c.Source.Event)
                    || !ReferenceEquals(repository.Events[(int)c.Source.ResourceOffset], c.Trigger)
                    || c.Source.Stream.Realm != "batch"
                    || c.Source.NextCursor == EventCursor.Start))
            {
                throw new InvalidOperationException("Lost projector event, context, or cancellation token");
            }

            repository.Projections.AddRange(contexts);
            repository.Calls.Add("root:" + string.Join(",", contexts.Select(c => c.Trigger.Amount)));
            return ValueTask.FromResult(Result.Success);
        }

        public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<Child>> contexts, CancellationToken ct)
        {
            if (ct != repository.Token || contexts.Any(c => !ReferenceEquals(c.Trigger, c.Source.Event)
                    || !ReferenceEquals(repository.Events[(int)c.Source.ResourceOffset], c.Trigger)
                    || c.Source.Stream.Realm != "batch"
                    || c.Source.NextCursor == EventCursor.Start))
            {
                throw new InvalidOperationException("Lost projector event or cancellation token");
            }

            repository.Projections.AddRange(contexts);
            repository.Calls.Add("child:" + string.Join(",", contexts.Select(c => c.Trigger.Amount)));
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class Reaction(Repository repository) : IBatchReactorHandler<Root>, IReactorHandler<Child>
    {
        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<Root>> contexts, CancellationToken ct)
        {
            if (ct != repository.Token || contexts.Any(c => !ReferenceEquals(c.Trigger, c.Source.Event)))
                throw new InvalidOperationException("Lost reactor source or cancellation token");

            repository.Reactions.AddRange(contexts);
            repository.Calls.Add("root:" + string.Join(",", contexts.Select(c => c.Trigger.Amount)));
            return ValueTask.FromResult(Result.Success);
        }

        public ValueTask<Result> HandleAsync(IReactorContext<Child> context, CancellationToken ct)
        {
            if (ct != repository.Token || !ReferenceEquals(context.Trigger, context.Source.Event))
                throw new InvalidOperationException("Lost reactor source or cancellation token");

            repository.Reactions.Add(context);
            repository.Calls.Add("child:" + context.Trigger.Amount);
            return ValueTask.FromResult(Result.Success);
        }
    }
}
