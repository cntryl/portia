// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112

namespace Cntryl.Portia;

/// <summary>Projection authority remains in the application repository during recovery.</summary>
public sealed partial class ProjectionRecoveryTests
{
    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "native");

    /// <summary>Disposal failure must not obscure a refusal or advance its checkpoint.</summary>
    [Fact]
    public async Task ShouldPreserveHandlingFailureGivenCleanupFailure()
    {
        // Arrange
        var events = await EventsAsync();
        var native = new NativeStore { FailDispose = true, FailHandling = true };

        // Act
        var error = await Record.ExceptionAsync(() => new ProjectorRunner(events)
            .RunAsync(Probe(native), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());

        // Assert
        var diagnostic = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Handling, diagnostic.Stage);
        Assert.Equal(RequestErrorKind.Validation, diagnostic.Error?.Kind);
        Assert.IsType<IOException>(diagnostic.CleanupException);
        Assert.Equal(ProjectionCheckpoint.Start, native.Checkpoint);
        Assert.Equal(0, native.OpenTransactions);
        Assert.Equal(0, native.Changes);
    }

    /// <summary>A failing native commit reports its observed outcome and preserves confirmed progress.</summary>
    /// <param name="reportEvidence">Whether the store reports commit evidence to the runner.</param>
    /// <param name="confirmed">Whether the native commit was acknowledged.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ShouldRecordKnownOutcomeGivenFailureAfterNativeProjectionWrite(bool reportEvidence, bool confirmed)
    {
        // Arrange
        var reportedOutcome = confirmed ? ProjectionCommitOutcome.Committed : ProjectionCommitOutcome.Unconfirmed;
        var native = new NativeStore
        {
            AfterCommit = () => throw new IOException("projection completion failed"),
            ReportedOutcome = reportEvidence ? reportedOutcome : null
        };
        var events = await EventsAsync();

        // Act
        var exception = await Record.ExceptionAsync(() => new ProjectorRunner(events)
            .RunAsync(Probe(native), ProjectionCheckpoint.Start,
                ct: TestContext.Current.CancellationToken).AsTask());

        var progress = await new ProjectorRunner(events).RunAsync(Probe(native), native.Checkpoint,
            ct: TestContext.Current.CancellationToken);

        // Assert
        var diagnostic = Assert.IsType<ProcessorFailureException>(exception);
        Assert.Equal(!confirmed, diagnostic.CommitOutcomeUnknown);
        Assert.Equal(confirmed ? native.Checkpoint : ProjectionCheckpoint.Start, diagnostic.Checkpoint);
        Assert.Equal(await events.GetTailCursorAsync(Source, TestContext.Current.CancellationToken), progress.Cursor);
        Assert.Equal(0, native.OpenTransactions);
        Assert.Equal(2, native.Changes);
    }

    /// <summary>A confirmed commit followed by cleanup failure resumes without reapplying any event.</summary>
    [Fact]
    public async Task ShouldResumeWithoutReplayGivenConfirmedProjectionAndCleanupFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = await EventsAsync();
        var native = new NativeStore { FailDispose = true };

        // Act
        var error = await Record.ExceptionAsync(() => new ProjectorRunner(events)
            .RunAsync(Probe(native), ProjectionCheckpoint.Start, ct: ct).AsTask());
        var resumed = await new ProjectorRunner(events).RunAsync(Probe(native), native.Checkpoint, ct: ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Disposing, failure.Stage);
        Assert.Equal(native.Checkpoint, failure.Checkpoint);
        Assert.False(failure.CommitOutcomeUnknown);
        Assert.Equal(await events.GetTailCursorAsync(Source, ct), resumed.Cursor);
        Assert.Equal(2, native.Changes);
    }

    /// <summary>A worker that commits after its successor cannot apply rows or move the checkpoint back.</summary>
    [Fact]
    public async Task ShouldRejectStaleCommitGivenSuccessorAdvancedDuringHandling()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = await EventsAsync();
        var store = new Cntryl.Portia.Testing.InMemoryProjectionStore();
        var identity = new CheckpointIdentity("projection", Source);
        var successor = TestProcessors.Projector(new HandoffProjector(static () => Task.CompletedTask), store, Source,
            identity.ComponentName);
        var advanced = ProjectionCheckpoint.Start;
        var stale = TestProcessors.Projector(new HandoffProjector(async () =>
        {
            if (advanced == ProjectionCheckpoint.Start)
                advanced = await new ProjectorRunner(events).RunAsync(successor, ProjectionCheckpoint.Start, ct: ct);
        }), store, Source, identity.ComponentName);

        // Act
        var error = await Record.ExceptionAsync(() => new ProjectorRunner(events)
            .RunAsync(stale, ProjectionCheckpoint.Start, new ProjectionRunOptions { MaxBatchSize = 1 }, ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.IsType<ProjectionConcurrencyException>(failure.InnerException);
        Assert.False(failure.CommitOutcomeUnknown);
        Assert.Equal(await events.GetTailCursorAsync(Source, ct), advanced.Cursor);
        Assert.Equal(advanced, await store.LoadCheckpointAsync(identity, ct));
    }

    internal sealed class HandoffProjector(Func<Task> handOff) : IProjectorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            await handOff();
            return Result.Success;
        }
    }

    internal static async Task<InMemoryEventStore> EventsAsync()
    {
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        DomainEvent[] changes = [new ValueChanged(1), new ValueChanged(2)];

        for (var i = 0; i < changes.Length; i++)
        {
            changes[i].AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, (ulong)i + 1,
                DateTimeOffset.UtcNow));
        }

        await events.AppendAsync(new EventStreamAddress("test", "native", id.ToString()), 0, changes);
        return events;
    }

    internal static Projector Probe(NativeStore store) =>
        TestProcessors.Projector(new ProbeProjector(store), store, Source, "projection");

    internal sealed class ProbeProjector(NativeStore store) : IProjectorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            if (store.FailHandling)
                return ValueTask.FromResult(Result.Failure(RequestError.Validation("projection test refusal")));

            store.Staged++;
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class NativeStore : IProjectionStore
    {
        internal bool FailDispose { get; init; }
        internal bool FailHandling { get; set; }
        internal ProjectionCommitOutcome? ReportedOutcome { get; init; }
        internal Action? AfterCommit { get; set; }
        internal ProjectionCheckpoint Checkpoint { get; private set; }
        internal int Staged { get; set; }
        internal int Changes { get; private set; }
        internal int OpenTransactions { get; private set; }

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        ) => ValueTask.FromResult(Checkpoint);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
        {
            Assert.Equal(Checkpoint, context.Checkpoint);
            OpenTransactions++;
            var batch = new Batch(this);
            return ValueTask.FromResult<IProjectionBatch>(ReportedOutcome is { } outcome
                ? new ReportingBatch(batch, outcome)
                : batch);
        }

        sealed class ReportingBatch(Batch batch, ProjectionCommitOutcome outcome) : IProjectionBatch, IProjectionCommitEvidence
        {
            public ProjectionCommitOutcome CommitOutcome => outcome;

            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
                batch.CommitAsync(checkpoint, ct);

            public ValueTask DisposeAsync() => batch.DisposeAsync();
        }

        sealed class Batch(NativeStore store) : IProjectionBatch
        {
            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                store.Changes += store.Staged;
                store.Staged = 0;
                store.Checkpoint = checkpoint;
                store.AfterCommit?.Invoke();
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                store.OpenTransactions--;
                store.Staged = 0;
                return store.FailDispose
                    ? ValueTask.FromException(new IOException("cleanup"))
                    : ValueTask.CompletedTask;
            }
        }
    }
}
