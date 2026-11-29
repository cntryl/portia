using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class ProcessorBaseTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldCommitDataAndProgressAtBoundaryGivenInjectedRepository(bool batch)
    {
        // Arrange
        var events = await Seed();
        var repository = new Repository();
        Projector projector = batch ? new BatchAccounts(repository) : new Accounts(repository);
        var runner = new ProjectorRunner(events);

        // Act
        _ = await runner.RunAsync(projector, ProjectionCheckpoint.Start, new ProjectionRunOptions { MaxBatchSize = 2 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(6, repository.Value);
        Assert.Equal(await Cursors(events, batch ? [2, 3] : [1, 2, 3]), repository.Commits);
        Assert.Equal(batch ? 2 : 3, repository.Disposals);
        Assert.Equal(await events.CursorAfterAsync(AccountsPattern, 3), repository.Checkpoint.Cursor);
    }

    [Fact]
    public async Task ShouldRollBackAndResumeFromRepositoryCheckpointGivenFailedBatch()
    {
        // Arrange
        var events = await Seed();
        var repository = new Repository { Fail = true };

        // Act
        var runner = new ProjectorRunner(events);

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() =>
            runner.RunAsync(new BatchAccounts(repository), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());
        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.Equal(0, repository.Value);
        Assert.Equal(ProjectionCheckpoint.Start, repository.Checkpoint);
        Assert.Equal(1, repository.Disposals);
        repository.Fail = false;
        _ = await runner.RunAsync(new BatchAccounts(repository), repository.Checkpoint, ct: TestContext.Current.CancellationToken);
        Assert.Equal(6, repository.Value);
        Assert.Equal(await events.CursorAfterAsync(AccountsPattern, 3), repository.Checkpoint.Cursor);
    }

    [Fact]
    public void ShouldResolveProjectorGivenOnlyApplicationRepositoryRegistered()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddScoped<Repository>();
        _ = services.AddSingleton<IDomainEventReader, InMemoryEventStore>();
        _ = services.AddPortia().AddProjector<BatchAccounts>("BatchAccounts", WorkloadScope.Global);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        { ValidateScopes = true, ValidateOnBuild = true });

        // Act
        using var scope = provider.CreateScope();

        // Assert
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<BatchAccounts>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldOwnCheckpointsAndKeepPerEventCausalityGivenReactions(bool batch)
    {
        // Arrange
        var events = await Seed();
        var repository = new ReactionRepository();
        Reactor reactor = batch ? new BatchReaction(repository) : new Reaction(repository);

        // Act
        _ = await new ReactorRunner(events).RunAsync(reactor, ProjectionCheckpoint.Start, 2, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(await Cursors(events, batch ? [2, 3] : [1, 2, 3]), repository.Commits);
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
        var events = await Seed();
        var repository = new ReactionRepository { FailSave = true };
        Reactor reactor = batch ? new BatchReaction(repository) : new Reaction(repository);

        // Act
        var runner = new ReactorRunner(events);

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() =>
            runner.RunAsync(reactor, ProjectionCheckpoint.Start, 2, TestContext.Current.CancellationToken).AsTask());
        Assert.IsType<IOException>(failure.InnerException);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.Equal(ProjectionCheckpoint.Start, repository.Checkpoint);
        Assert.Equal(batch ? 2 : 1, repository.Contexts.Count);
        repository.FailSave = false;
        _ = await runner.RunAsync(reactor, repository.Checkpoint, 2, TestContext.Current.CancellationToken);
        Assert.Equal(batch ? 5 : 4, repository.Contexts.Count);
        Assert.Equal(repository.Contexts[0].CauseId, repository.Contexts[batch ? 2 : 1].CauseId);
        Assert.NotEqual(repository.Contexts[0].ExecutionId, repository.Contexts[batch ? 2 : 1].ExecutionId);
    }

    [Fact]
    public async Task ShouldDiscardBufferedWritesAndSkipCheckpointGivenCancellation()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var repository = new Repository { OnAdd = cancellation.Cancel };

        // Act
        var runner = new ProjectorRunner(await Seed());

        // Assert
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(new BatchAccounts(repository), ProjectionCheckpoint.Start, ct: cancellation.Token)
                .AsTask());
        Assert.Equal(0, repository.Value);
        Assert.Equal(ProjectionCheckpoint.Start, repository.Checkpoint);
        Assert.Equal(1, repository.Disposals);
    }

    static readonly EventStreamPattern AccountsPattern = EventStreamPattern.ForPattern("bases", "accounts");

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

    sealed class Reaction(ReactionRepository repository)
        : Reactor(repository, AccountsPattern)
    {
        protected override ValueTask<Result> ReactToEventAsync(
            DomainEventRecord record,
            IExecutionContext context,
            CancellationToken ct
        )
        {
            repository.Contexts.Add((IReactorContext)context);
            return ValueTask.FromResult(Result.Success);
        }
    }

    sealed class BatchReaction(ReactionRepository repository)
        : BatchReactor(repository, AccountsPattern)
    {
        protected override ValueTask<Result> ReactBatchAsync(
            IReadOnlyList<IReactorContext> contexts,
            CancellationToken ct
        )
        {
            repository.Contexts.AddRange(contexts);
            return ValueTask.FromResult(Result.Success);
        }
    }

    sealed class ReactionRepository : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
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
            {
                throw new IOException("Checkpoint write failed");
            }

            Checkpoint = checkpoint;
            Commits.Add(checkpoint.Cursor);
            return ValueTask.CompletedTask;
        }
    }

    sealed class Accounts(Repository repository)
        : Projector(repository, AccountsPattern)
    {
        protected override ValueTask<Result> ProjectEventAsync(
            DomainEventRecord record,
            IProjectorContext context,
            CancellationToken ct
        )
        {
            repository.Add(((Deposited)record.Event).Amount);
            return ValueTask.FromResult(Result.Success);
        }
    }

    sealed class BatchAccounts(Repository repository)
        : BatchProjector(repository, AccountsPattern)
    {
        protected override ValueTask<Result> ProjectBatchAsync(
            IReadOnlyList<DomainEventRecord> records,
            IProjectorContext context,
            CancellationToken ct
        )
        {
            foreach (var record in records)
                repository.Add(((Deposited)record.Event).Amount);

            return ValueTask.FromResult(Result.Success);
        }
    }

    sealed class Repository : IProjectionStore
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
                {
                    throw new InvalidOperationException("Commit failed");
                }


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
