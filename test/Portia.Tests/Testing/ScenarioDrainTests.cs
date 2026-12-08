namespace Cntryl.Portia;

/// <summary>Finite scenario histories retain bounded production passes and committed progress.</summary>
public sealed class ScenarioDrainTests
{
    /// <summary>Batch bases drain mixed matching and nonmatching records in delivery order.</summary>
    [Theory]
    [InlineData(4097, false)]
    [InlineData(8193, false)]
    [InlineData(4097, true)]
    [InlineData(8193, true)]
    public async Task ShouldDrainGivenBatchAndMixedHistories(int count, bool reaction)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = Enumerable.Range(0, count).Select(index => index % 2 == 0
            ? (DomainEvent)new UserCreated(Uuid.CreateVersion4())
            : new ValueChanged(index)).ToArray();
        var expected = events.OfType<UserCreated>().Select(ev => ev.UserId).ToArray();
        var seen = new List<Uuid>();

        // Act
        if (reaction)
            await new ReactorScenario().Given(events).RunAsync(DrainReactor.Create(new InMemoryProjectionCheckpointStore(), seen), ct);
        else
            await new ProjectorScenario().Given(events).RunAsync(DrainProjector.Create(new InMemoryProjectionStore(), seen), ct);

        // Assert
        Assert.Equal(expected, seen);
    }

    /// <summary>A second-pass handler failure preserves the checkpoint of the first successful pass.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldPropagateFailureAndKeepCommittedProgressGivenSuffixFailure(bool reaction)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = Enumerable.Range(0, 4097).Select(_ => (DomainEvent)new UserCreated(Uuid.CreateVersion4())).ToArray();
        var failure = new InvalidOperationException("suffix failed");
        var seen = new List<Uuid>();
        var checkpoints = new InMemoryProjectionCheckpointStore();
        var projections = new InMemoryProjectionStore();
        var reactor = DrainReactor.Create(checkpoints, seen, failure);
        var projector = DrainProjector.Create(projections, seen, failure);

        // Act
        var error = await Record.ExceptionAsync(() => reaction
            ? new ReactorScenario().Given(events).RunAsync(reactor, ct)
            : new ProjectorScenario().Given(events).RunAsync(projector, ct));

        // Assert
        Assert.Same(failure, Assert.IsType<ProcessorFailureException>(error).InnerException);
        var checkpoint = reaction
            ? await checkpoints.LoadAsync(new CheckpointIdentity(reactor.Name, reactor.Pattern), ct)
            : await projections.LoadCheckpointAsync(new CheckpointIdentity(projector.Name, projector.Pattern), ct);
        Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
        Assert.Equal(events.Take(4096).OfType<UserCreated>().Select(ev => ev.UserId), seen);
    }

    /// <summary>Cancellation after a committed pass stops processing before the next pass.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldObserveCancellationGivenCancellationBetweenPasses(bool reaction)
    {
        // Arrange
        var ids = Enumerable.Range(0, 4097).Select(_ => Uuid.CreateVersion4()).ToArray();
        var events = ids.Select(id => (DomainEvent)new UserCreated(id)).ToArray();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var seen = new List<Uuid>();
        var checkpoints = new CancelAfterPassCheckpointStore(new InMemoryProjectionCheckpointStore(),
            cancellation, () => seen.Count == 4096);
        var projections = new CancelAfterPassStore(new InMemoryProjectionStore(), cancellation, () => seen.Count == 4096);
        var reactor = DrainReactor.Create(checkpoints, seen);
        var projector = DrainProjector.Create(projections, seen);

        // Act
        var error = await Record.ExceptionAsync(() => reaction
            ? new ReactorScenario().Given(events).RunAsync(reactor, cancellation.Token)
            : new ProjectorScenario().Given(events).RunAsync(projector, cancellation.Token));

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(ids.Take(4096), seen);
    }

    sealed class CancelAfterPassCheckpointStore(
        IProjectionCheckpointStore inner,
        CancellationTokenSource cancellation,
        Func<bool> passCompleted)
        : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
            => inner.LoadAsync(identity, ct);

        public async ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            await inner.SaveAsync(identity, checkpoint, ct);

            if (passCompleted())
                cancellation.Cancel();
        }

        async ValueTask IConditionalProjectionCheckpointStore.SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        )
        {
            if (inner is not IConditionalProjectionCheckpointStore conditional)
                throw new InvalidOperationException("The wrapped checkpoint store must support conditional saves.");

            await conditional.SaveAsync(identity, expected, checkpoint, ct);

            if (passCompleted())
                cancellation.Cancel();
        }
    }

    /// <summary>Caller cancellation inside a batch propagates with no committed progress.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldObserveCancellationGivenCancellationWithinPass(bool reaction)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = Enumerable.Range(0, 600).Select(_ => (DomainEvent)new UserCreated(Uuid.CreateVersion4())).ToArray();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var seen = new List<Uuid>();
        var checkpoints = new InMemoryProjectionCheckpointStore();
        var projections = new InMemoryProjectionStore();
        var reactor = DrainReactor.Create(checkpoints, seen, cancellation: cancellation);
        var projector = DrainProjector.Create(projections, seen, cancellation: cancellation);

        // Act
        var error = await Record.ExceptionAsync(() => reaction
            ? new ReactorScenario().Given(events).RunAsync(reactor, cancellation.Token)
            : new ProjectorScenario().Given(events).RunAsync(projector, cancellation.Token));

        // Assert
        Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        var checkpoint = reaction
            ? await checkpoints.LoadAsync(new CheckpointIdentity(reactor.Name, reactor.Pattern), ct)
            : await projections.LoadCheckpointAsync(new CheckpointIdentity(projector.Name, projector.Pattern), ct);
        Assert.Equal(ProjectionCheckpoint.Start, checkpoint);
        Assert.Equal(300, seen.Count);
    }

    internal sealed class DrainProjector(List<Uuid> seen, Exception? failure, CancellationTokenSource? cancellation)
        : IProjectorHandler<UserCreated>
    {
        static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "users");

        public static Projector Create(
            IProjectionStore store,
            List<Uuid> seen,
            Exception? failure = null,
            CancellationTokenSource? cancellation = null
        ) => TestProcessors.Projector(DrainProjector.Create(seen, failure, cancellation), store, Source, "drain-projector");

        public ValueTask<Result> HandleAsync(IProjectorContext<UserCreated> context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (seen.Count == 4096 && failure is not null)
                throw failure;

            seen.Add(context.Trigger.UserId);

            if (seen.Count == 300)
                cancellation?.Cancel();

            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class DrainReactor(List<Uuid> seen, Exception? failure, CancellationTokenSource? cancellation)
        : IBatchReactorHandler<UserCreated>
    {
        static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "users");

        public static Reactor Create(
            IProjectionCheckpointStore store,
            List<Uuid> seen,
            Exception? failure = null,
            CancellationTokenSource? cancellation = null
        ) => TestProcessors.Reactor(DrainReactor.Create(seen, failure, cancellation), store, Source, "drain-reactor");

        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<UserCreated>> contexts, CancellationToken ct)
        {
            foreach (var context in contexts)
            {
                ct.ThrowIfCancellationRequested();

                if (seen.Count == 4096 && failure is not null)
                    throw failure;

                seen.Add(context.Trigger.UserId);

                if (seen.Count == 300)
                    cancellation?.Cancel();
            }

            return ValueTask.FromResult(Result.Success);
        }
    }

    sealed class CancelAfterPassStore(
        IProjectionStore inner,
        CancellationTokenSource cancellation,
        Func<bool> passCompleted) : IProjectionStore
    {
        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        )
            => inner.LoadCheckpointAsync(identity, ct);

        public async ValueTask<IProjectionBatch> BeginAsync(
            ProjectionBatchContext context,
            CancellationToken ct = default
        )
            => new Batch(await inner.BeginAsync(context, ct), cancellation, passCompleted);

        sealed class Batch(
            IProjectionBatch innerBatch,
            CancellationTokenSource cancellation,
            Func<bool> passCompleted) : IProjectionBatch
        {
            public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                await innerBatch.CommitAsync(checkpoint, ct);

                if (passCompleted())
                    cancellation.Cancel();
            }

            public ValueTask DisposeAsync() => innerBatch.DisposeAsync();
        }
    }
}
