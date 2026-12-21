// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112

namespace Cntryl.Portia;

public sealed class ProcessorHostTests
{
    [Fact]
    public async Task ShouldCommitDataAndProgressAtBoundaryGivenInjectedRepository()
    {
        // Arrange
        var events = await Seed();
        var repository = new Repository();
        var projector = TestProcessors.Projector(new Accounts(repository), repository, AccountsPattern, "accounts");
        var runner = new ProjectorRunner(events);

        // Act
        _ = await runner.RunAsync(projector, ProjectionCheckpoint.Start, new ProjectionRunOptions { MaxBatchSize = 2 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(6, repository.Value);
        Assert.Equal(await Cursors(events, [2, 3]), repository.Commits);
        Assert.Equal(2, repository.Disposals);
        Assert.Equal(await events.CursorAfterAsync(AccountsPattern, 3), repository.Checkpoint.Cursor);
    }

    [Fact]
    public async Task ShouldRollBackAndResumeFromRepositoryCheckpointGivenFailedBatch()
    {
        // Arrange
        var events = await Seed();
        var repository = new Repository { Fail = true };
        var projector = TestProcessors.Projector(new Accounts(repository), repository, AccountsPattern, "accounts");

        // Act
        var runner = new ProjectorRunner(events);

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() =>
            runner.RunAsync(projector, ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());
        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.Equal(0, repository.Value);
        Assert.Equal(ProjectionCheckpoint.Start, repository.Checkpoint);
        Assert.Equal(1, repository.Disposals);
        repository.Fail = false;
        _ = await runner.RunAsync(projector, repository.Checkpoint, ct: TestContext.Current.CancellationToken);
        Assert.Equal(6, repository.Value);
        Assert.Equal(await events.CursorAfterAsync(AccountsPattern, 3), repository.Checkpoint.Cursor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldOwnCheckpointsAndKeepPerEventCausalityGivenReactions(bool batch)
    {
        // Arrange
        var events = await Seed();
        var repository = new ReactionRepository();
        var reactor = HostReaction(repository, batch);

        // Act
        _ = await new ReactorRunner(events).RunAsync(reactor, ProjectionCheckpoint.Start, 2, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(await Cursors(events, [2, 3]), repository.Commits);
        Assert.Equal(3, repository.Contexts.Select(c => c.ExecutionId).Distinct().Count());
        Assert.All(repository.Contexts, context =>
        {
            Assert.True(RequestActor.IsSystem(context.Actor));
            Assert.Equal(context.Source.Event.Metadata.EventId, context.CauseId);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReplayEffectsWithoutAdvancingProgressGivenFailedReactionCheckpoint(bool batch)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = await Seed();
        var repository = new ReactionRepository { FailSave = true };
        var reactor = HostReaction(repository, batch);
        var runner = new ReactorRunner(events);

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start, 2, ct).AsTask());
        var saved = repository.Checkpoint;
        var beforeReplay = repository.Contexts.Count;
        repository.FailSave = false;
        _ = await runner.RunAsync(reactor, saved, 2, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.Equal(ProjectionCheckpoint.Start, saved);
        Assert.Equal(2, beforeReplay);
        Assert.Equal(5, repository.Contexts.Count);
        Assert.Equal(repository.Contexts.Take(2).Select(context => context.CauseId),
            repository.Contexts.Skip(2).Take(2).Select(context => context.CauseId));
        Assert.Equal(5, repository.Contexts.Select(context => context.ExecutionId).Distinct().Count());
    }

    [Fact]
    public async Task ShouldDiscardBufferedWritesAndSkipCheckpointGivenCancellation()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var repository = new Repository { OnAdd = cancellation.Cancel };
        var projector = TestProcessors.Projector(new Accounts(repository), repository, AccountsPattern, "accounts");

        // Act
        var runner = new ProjectorRunner(await Seed());

        // Assert
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(projector, ProjectionCheckpoint.Start, ct: cancellation.Token).AsTask());
        Assert.Equal(0, repository.Value);
        Assert.Equal(ProjectionCheckpoint.Start, repository.Checkpoint);
        Assert.Equal(1, repository.Disposals);
    }

    static readonly EventStreamPattern AccountsPattern = EventStreamPattern.ForPattern("bases", "accounts");

    static Reactor HostReaction(ReactionRepository repository, bool batch) => batch
        ? TestProcessors.Reactor(new BatchReaction(repository), repository, AccountsPattern, "reaction")
        : TestProcessors.Reactor(new Reaction(repository), repository, AccountsPattern, "reaction");

    static async Task<EventCursor[]> Cursors(InMemoryEventStore events, int[] counts)
    {
        var cursors = new EventCursor[counts.Length];

        for (var index = 0; index < counts.Length; index++)
            cursors[index] = await events.CursorAfterAsync(AccountsPattern, counts[index]);

        return cursors;
    }

    static async Task<InMemoryEventStore> Seed()
    {
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("bases", "accounts", id.ToString()), 0,
        [
            DomainEventSeed.Attach(new Deposited(1), id, 1), DomainEventSeed.Attach(new Deposited(2), id, 2),
            DomainEventSeed.Attach(new Deposited(3), id, 3)
        ]);
        return events;
    }

    internal sealed class Reaction(ReactionRepository repository) : IReactorHandler<Deposited>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<Deposited> context, CancellationToken ct)
        {
            repository.Contexts.Add(context);
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class BatchReaction(ReactionRepository repository) : IBatchReactorHandler<Deposited>
    {
        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<Deposited>> contexts, CancellationToken ct)
        {
            repository.Contexts.AddRange(contexts);
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class ReactionRepository : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        public ProjectionCheckpoint Checkpoint;
        public bool FailSave;
        public List<EventCursor> Commits { get; } = [];
        public List<IReactorContext> Contexts { get; } = [];

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            ValueTask.FromResult(Checkpoint);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            if (Checkpoint != expected)
                throw new ProjectionConcurrencyException("The reaction checkpoint changed.");

            return SaveAsync(identity, checkpoint, ct);
        }

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            if (FailSave)
                throw new IOException("Checkpoint write failed");

            Checkpoint = checkpoint;
            Commits.Add(checkpoint.Cursor);
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class Accounts(Repository repository) : IProjectorHandler<Deposited>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<Deposited> context, CancellationToken ct)
        {
            repository.Add(context.Trigger.Amount);
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class Repository : IProjectionStore
    {
        public ProjectionCheckpoint Checkpoint;
        public int Disposals;
        public bool Fail;
        public Action? OnAdd;
        public int Value;
        int _pending;
        public List<EventCursor> Commits { get; } = [];

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        ) => ValueTask.FromResult(Checkpoint);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
        {
            _pending = 0;
            return ValueTask.FromResult<IProjectionBatch>(new Batch(this));
        }

        public void Add(int value)
        {
            _pending += value;
            OnAdd?.Invoke();
        }

        sealed class Batch(Repository repository) : IProjectionBatch
        {
            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();

                if (repository.Fail)
                    throw new InvalidOperationException("Commit failed");

                repository.Value += repository._pending;
                repository.Checkpoint = checkpoint;
                repository.Commits.Add(checkpoint.Cursor);
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                repository._pending = 0;
                repository.Disposals++;
                return ValueTask.CompletedTask;
            }
        }
    }
}
