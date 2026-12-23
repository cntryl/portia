using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>
///     Verifies checkpointed reactor execution.
/// </summary>
public sealed class ReactorRunnerTests
{
    /// <summary>An admitted pass can yield to peers after one committed batch.</summary>
    [Fact]
    public async Task ShouldYieldAfterCommitGivenCompetingWork()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = await StoreValuesAsync(1, 2, 3);
        var handler = new RecordingBatchReactor();
        var checkpoints = new InMemoryProjectionCheckpointStore();
        var reactor = TestProcessors.Reactor(handler, checkpoints, Source, "yielding");
        var runner = new ReactorRunner(store);
        var options = new ProjectionRunOptions { MaxBatchSize = 2, ShouldYield = static () => true };

        // Act
        var result = await runner.ExecutePassAsync(null, reactor, ProjectionCheckpoint.Start, options, ct: ct);

        // Assert
        Assert.True(result.ContinueImmediately);
        Assert.Equal([2], handler.BatchSizes);
        Assert.Equal(await store.CursorAfterAsync(Source, 2), result.Checkpoint.Cursor);
        Assert.Equal(result.Checkpoint, await checkpoints.LoadAsync(new CheckpointIdentity("yielding", Source), ct));
    }

    /// <summary>
    ///     Verifies that every currently readable event is dispatched and the checkpoint advances
    ///     past the last one.
    /// </summary>
    [Fact]
    public async Task ShouldDispatchReadableEventsAndAdvanceCheckpointGivenRun()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "reactors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [
            Committed(new ValueChanged(40), id, 1),
            Committed(new ValueIncremented(1), id, 2),
            Committed(new ValueIncremented(1), id, 3)
        ], TestContext.Current.CancellationToken);
        var repository = new RecordingAggregateRepository();
        var handler = new TestReactor(repository);
        var reactor = Host(handler);
        var runner = new ReactorRunner(store);

        // Act
        var checkpoint = await runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken);

        // Assert
        var target = Assert.Single(repository.SavedAggregates);
        Assert.Equal(40, target.Value);
        Assert.Equal(1, handler.LastIncrementAmount);
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 3), checkpoint.Cursor);
    }

    /// <summary>A checkpoint issued by another store fails without advancing or invoking handlers.</summary>
    [Fact]
    public async Task ShouldRejectUnreadableCheckpointGivenCursorFromAnotherStore()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var repository = new RecordingAggregateRepository();
        var handler = new TestReactor(repository);
        var reactor = Host(handler);
        var runner = new ReactorRunner(store);
        var other = await StoreValuesAsync(1, 2, 3);
        var checkpoint = new ProjectionCheckpoint(await other.GetTailCursorAsync(reactor.Pattern, TestContext.Current.CancellationToken));

        // Act
        var error = await Record.ExceptionAsync(() =>
            runner.RunAsync(reactor, checkpoint, ct: TestContext.Current.CancellationToken).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Equal(checkpoint, failure.Checkpoint);
        _ = Assert.IsType<InvalidEventCursorException>(failure.InnerException);
        Assert.Empty(repository.SavedAggregates);
    }

    /// <summary>Rejects an older pass after a newer owner has advanced the checkpoint.</summary>
    [Fact]
    public async Task ShouldRejectStaleCheckpointWriterGivenConcurrentPasses()
    {
        // Arrange
        var store = new InMemoryProjectionCheckpointStore();
        var identity = new CheckpointIdentity("reactor", EventStreamPattern.ForPattern("test"));
        var expected = ProjectionCheckpoint.Start;
        var winner = new ProjectionCheckpoint(new EventCursor("2"));
        var stale = new ProjectionCheckpoint(new EventCursor("1"));

        // Act
        await ((IConditionalProjectionCheckpointStore)store).SaveAsync(identity, expected, winner,
            TestContext.Current.CancellationToken);
        var exception = await Record.ExceptionAsync(() =>
            ((IConditionalProjectionCheckpointStore)store).SaveAsync(identity, expected, stale,
                TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.IsType<ProjectionConcurrencyException>(exception);
        Assert.Equal(winner, await store.LoadAsync(identity, TestContext.Current.CancellationToken));
    }

    /// <summary>A worker that finishes after its successor cannot move the checkpoint back.</summary>
    [Fact]
    public async Task ShouldRejectStaleSaveGivenSuccessorAdvancedDuringHandling()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = await StoreValuesAsync(1, 2, 3);
        var checkpoints = new RecordingCheckpointStore();
        var successor = TestProcessors.Reactor(new RecordingSingleReactor(), checkpoints, Source, "handoff");
        var advanced = ProjectionCheckpoint.Start;
        var stale = TestProcessors.Reactor(new HandoffReactor(async () =>
            advanced = await new ReactorRunner(events).RunAsync(successor, ProjectionCheckpoint.Start, ct: ct)),
            checkpoints, Source, "handoff");

        // Act
        var error = await Record.ExceptionAsync(() => new ReactorRunner(events)
            .RunAsync(stale, ProjectionCheckpoint.Start, 1, ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.IsType<ProjectionConcurrencyException>(failure.InnerException);
        Assert.False(failure.CommitOutcomeUnknown);
        Assert.Equal(await events.CursorAfterAsync(Source, 3), advanced.Cursor);
        Assert.Equal(advanced, await checkpoints.LoadAsync(new CheckpointIdentity("handoff", Source), ct));
        Assert.Single(checkpoints.SavedCursors);
    }

    internal sealed class HandoffReactor(Func<Task> handOff) : IReactorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            await handOff();
            return Result.Success;
        }
    }

    /// <summary>An unsupported checkpoint store is rejected before reactor effects run.</summary>
    [Fact]
    public async Task ShouldSkipReactorInvocationGivenUnsupportedCheckpointStore()
    {
        // Arrange
        var runner = new ReactorRunner(await StoreValuesAsync(1));
        var handler = new RecordingBatchReactor();
        var reactor = TestProcessors.Reactor(handler, new UnconditionalCheckpointStore(), Source, "recording-batch");

        // Act
        var failure = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start,
            ct: TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Empty(handler.BatchSizes);
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains(nameof(IConditionalProjectionCheckpointStore), error.Message, StringComparison.Ordinal);
    }

    sealed class UnconditionalCheckpointStore : IProjectionCheckpointStore
    {
        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
            => ValueTask.FromResult(ProjectionCheckpoint.Start);

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

    /// <summary>The legacy integer overload preserves its public parameter name on validation.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ShouldNameLegacyBatchSizeParameterGivenRejected(int maxBatchSize)
    {
        // Arrange
        var runner = new ReactorRunner(new InMemoryEventStore());

        // Act
        var handler = new TestReactor(new RecordingAggregateRepository());
        var reactor = Host(handler);

        // Assert
        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            runner.RunAsync(reactor, ProjectionCheckpoint.Start, maxBatchSize, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(nameof(maxBatchSize), exception.ParamName);
    }

    /// <summary>The options entry point bounds a pass and resumes from durable progress.</summary>
    [Fact]
    public async Task ShouldBoundPassAndResumeGivenOptionsEntryPoint()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "reactors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [
            Committed(new ValueChanged(1), id, 1),
            Committed(new ValueChanged(2), id, 2),
            Committed(new ValueChanged(3), id, 3)
        ], TestContext.Current.CancellationToken);
        var handler = new TestReactor(new RecordingAggregateRepository());
        var reactor = Host(handler);
        var runner = new ReactorRunner(store);
        var options = new ProjectionRunOptions { MaxEventsPerPass = 2 };

        var first = await runner.RunPassAsync(reactor, ProjectionCheckpoint.Start, options, TestContext.Current.CancellationToken);

        // Act
        var second = await runner.RunPassAsync(reactor, first, options, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 2), first.Cursor);
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 3), second.Cursor);
    }

    /// <summary>A batch reactor cannot enumerate beyond a pass budget smaller than its batch.</summary>
    [Fact]
    public async Task ShouldBoundPassAndResumeGivenBatchWithoutReadingAhead()
    {
        // Arrange
        var store = await StoreValuesAsync(1, 2, 3);
        var checkpoints = new RecordingCheckpointStore();
        var handler = new RecordingBatchReactor();
        var reactor = TestProcessors.Reactor(handler, checkpoints, Source, "recording-batch");
        var runner = new ReactorRunner(store);
        var options = new ProjectionRunOptions { MaxBatchSize = 8, MaxEventsPerPass = 2 };

        var first = await runner.RunPassAsync(reactor, ProjectionCheckpoint.Start, options, TestContext.Current.CancellationToken);

        // Act
        var second = await runner.RunPassAsync(reactor, first, options, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 2), first.Cursor);
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 3), second.Cursor);
        Assert.Equal([2, 1], handler.BatchSizes);
        Assert.Equal([1UL, 2UL, 3UL], handler.AggregateVersions);
        Assert.Equal([(await store.CursorAfterAsync(reactor.Pattern, 2)).ToString(), (await store.CursorAfterAsync(reactor.Pattern, 3)).ToString()], checkpoints.SavedCursors);
    }

    /// <summary>A batch reactor saves full and partial batches at a non-divisible pass budget.</summary>
    [Fact]
    public async Task ShouldCommitPartialBatchAndResumeGivenNonDivisiblePassBudget()
    {
        // Arrange
        var store = await StoreValuesAsync(1, 2, 3, 4, 5, 6);
        var checkpoints = new RecordingCheckpointStore();
        var handler = new RecordingBatchReactor();
        var reactor = TestProcessors.Reactor(handler, checkpoints, Source, "recording-batch");
        var runner = new ReactorRunner(store);
        var options = new ProjectionRunOptions { MaxBatchSize = 3, MaxEventsPerPass = 5 };

        var first = await runner.RunPassAsync(reactor, ProjectionCheckpoint.Start, options, TestContext.Current.CancellationToken);

        // Act
        var second = await runner.RunPassAsync(reactor, first, options, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 5), first.Cursor);
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 6), second.Cursor);
        Assert.Equal([3, 2, 1], handler.BatchSizes);
        Assert.Equal([1UL, 2UL, 3UL, 4UL, 5UL, 6UL], handler.AggregateVersions);
        Assert.Equal([(await store.CursorAfterAsync(reactor.Pattern, 3)).ToString(), (await store.CursorAfterAsync(reactor.Pattern, 5)).ToString(), (await store.CursorAfterAsync(reactor.Pattern, 6)).ToString()], checkpoints.SavedCursors);
    }

    /// <summary>Single-event handlers run in order while Portia saves each full or partial checkpoint batch.</summary>
    [Fact]
    public async Task ShouldBatchCheckpointSavesGivenSingleEventHandlers()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = await StoreValuesAsync(1, 2, 3, 4, 5, 6);
        var checkpoints = new RecordingCheckpointStore();
        var handler = new RecordingSingleReactor();
        var reactor = TestProcessors.Reactor(handler, checkpoints, Source, "recording-single");
        var runner = new ReactorRunner(store);
        var options = new ProjectionRunOptions { MaxBatchSize = 3, MaxEventsPerPass = 5 };
        var third = await store.CursorAfterAsync(Source, 3);
        var fifth = await store.CursorAfterAsync(Source, 5);
        var sixth = await store.CursorAfterAsync(Source, 6);

        // Act
        var first = await runner.RunPassAsync(reactor, ProjectionCheckpoint.Start, options, ct);
        var second = await runner.RunPassAsync(reactor, first, options, ct);

        // Assert
        Assert.Equal(fifth, first.Cursor);
        Assert.Equal(sixth, second.Cursor);
        Assert.Equal([1UL, 2UL, 3UL, 4UL, 5UL, 6UL], handler.AggregateVersions);
        Assert.Equal([third.ToString(), fifth.ToString(), sixth.ToString()], checkpoints.SavedCursors);
    }

    /// <summary>The last successful checkpoint bounds replay of ordered single-event effects.</summary>
    [Fact]
    public async Task ShouldReplayWithSameEffectIdGivenFailureWithinSingleEventBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = await StoreValuesAsync(1, 2, 3, 4, 5);
        var checkpoints = new RecordingCheckpointStore();
        var handler = new RecordingSingleReactor { FailOnVersion = 4 };
        var reactor = TestProcessors.Reactor(handler, checkpoints, Source, "recording-single");
        var runner = new ReactorRunner(store);
        var second = await store.CursorAfterAsync(Source, 2);
        var fifth = await store.CursorAfterAsync(Source, 5);

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start, 2, ct).AsTask());
        var saved = await checkpoints.LoadAsync(new CheckpointIdentity(reactor.Name, Source), ct);
        handler.FailOnVersion = null;
        var completed = await runner.RunAsync(reactor, saved, 2, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
        Assert.Equal(saved, failure.Checkpoint);
        Assert.Equal(second, saved.Cursor);
        Assert.Equal(fifth, completed.Cursor);
        Assert.Equal([1UL, 2UL, 3UL, 4UL, 3UL, 4UL, 5UL], handler.AggregateVersions);
        Assert.Equal(handler.EffectIds[2], handler.EffectIds[4]);
        Assert.Equal(handler.EffectIds[3], handler.EffectIds[5]);
    }

    /// <summary>Actor snapshots exposed by one reaction cannot mutate another reaction in the same pass.</summary>
    [Fact]
    public async Task ShouldIsolateExposedActorsGivenOnePass()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "reactors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [
            Committed(new ValueChanged(1), id, 1),
            Committed(new ValueChanged(2), id, 2)
        ], TestContext.Current.CancellationToken);
        var handler = new ActorIsolationReactor();
        var reactor = TestProcessors.Reactor(handler, new InMemoryProjectionCheckpointStore(), Source, "actor-isolation");

        // Act
        _ = await new ReactorRunner(store).RunAsync(reactor, ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal([false, false], handler.SawMutation);
    }

    /// <summary>
    ///     Documents the behavior when a caller doesn't opt into checkpointed batching (no
    ///     <see cref="IProjectionCheckpointStore" /> passed to <c>ReactorRunner.RunAsync</c>):
    ///     a failure partway through a pass returns no checkpoint at all, and a subsequent retry
    ///     re-reacts to every event already successfully handled earlier in that same pass. See
    ///     <see cref="ShouldOnlyReprocessCurrentBatchGivenCheckpointStoreIsSuppliedAndMidPassFailureOccurs" />
    ///     for the bounded version of this same scenario.
    /// </summary>
    [Fact]
    public async Task ShouldReprocessHandledEventsOnRetryGivenMidPassFailure()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "reactors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [
            Committed(new ValueChanged(1), id, 1),
            Committed(new ValueChanged(2), id, 2),
            Committed(new ValueChanged(3), id, 3)
        ], TestContext.Current.CancellationToken);
        var handler = new FlakyOnSecondEventReactor();
        var reactor = TestProcessors.Reactor(handler, new InMemoryProjectionCheckpointStore(),
            FlakyOnSecondEventReactor.Source, FlakyOnSecondEventReactor.Name);

        // Act
        var runner = new ReactorRunner(store);


        // First pass fails on the second event — no checkpoint is returned at all.
        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() =>
            runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());
        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
        Assert.Equal([1], handler.HandledValues);

        // A caller has nothing but the original (unchanged) checkpoint to retry from — the only
        // option is starting the whole pass over.
        var checkpoint = await runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken);

        // Event 1 was handled a second time on retry, even though it succeeded the first time —
        // exactly the "no bound on redone work, side effects may not be idempotent" gap.
        Assert.Equal([1, 1, 2, 3], handler.HandledValues);
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 3), checkpoint.Cursor);
    }

    /// <summary>
    ///     Verifies the fix: when a caller supplies an <see cref="IProjectionCheckpointStore" /> and
    ///     a bounded batch size, a failure partway through a pass only loses progress back to the
    ///     start of the *current* batch — not the whole pass. Four events, batch size 2, the fourth
    ///     event fails: the first batch (events 1-2) must already be durably checkpointed by the time
    ///     the failure happens, so a retry starting from that saved checkpoint only re-reacts to
    ///     events 3-4, never events 1-2 again.
    /// </summary>
    [Fact]
    public async Task ShouldOnlyReprocessCurrentBatchGivenCheckpointStoreIsSuppliedAndMidPassFailureOccurs()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "reactors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [
            Committed(new ValueChanged(1), id, 1),
            Committed(new ValueChanged(2), id, 2),
            Committed(new ValueChanged(3), id, 3),
            Committed(new ValueChanged(4), id, 4)
        ], TestContext.Current.CancellationToken);
        var runner = new ReactorRunner(store);
        var checkpointStore = new InMemoryProjectionCheckpointStore();

        // Act
        var handler = new FlakyOnThirdEventReactor();
        var reactor = TestProcessors.Reactor(handler, checkpointStore, FlakyOnThirdEventReactor.Source,
            FlakyOnThirdEventReactor.Name);

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() =>
            runner.RunAsync(reactor, ProjectionCheckpoint.Start, 2, TestContext.Current.CancellationToken).AsTask());
        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);

        // The first batch (events 1-2) must already be durably saved — not just held in memory —
        // by the time the second batch's failure propagates.
        var savedAfterFailure = await checkpointStore.LoadAsync(new CheckpointIdentity(reactor.Name, reactor.Pattern), TestContext.Current.CancellationToken);
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 2), savedAfterFailure.Cursor);
        Assert.Equal([1, 2], handler.HandledValues);

        // Retrying from the saved checkpoint (not ProjectionCheckpoint.Start) only re-reacts to
        // events 3-4 — events 1-2 are never handled a second time.
        var resumeFrom = await checkpointStore.LoadAsync(new CheckpointIdentity(reactor.Name, reactor.Pattern), TestContext.Current.CancellationToken);
        var finalCheckpoint = await runner.RunAsync(reactor, resumeFrom, 2, TestContext.Current.CancellationToken);

        Assert.Equal([1, 2, 3, 4], handler.HandledValues);
        Assert.Equal(await store.CursorAfterAsync(reactor.Pattern, 4), finalCheckpoint.Cursor);
    }

    static T Committed<T>(T ev, Uuid aggregateId, ulong aggregateVersion)
        where T : DomainEvent
    {
        ev.AttachMetadata(new DomainEventMetadata(
            Uuid.CreateVersion4(),
            aggregateId,
            aggregateVersion,
            DateTimeOffset.UtcNow));
        return ev;
    }

    static async Task<InMemoryEventStore> StoreValuesAsync(params int[] values)
    {
        var id = Uuid.CreateVersion4();
        var store = new InMemoryEventStore();
        await store.AppendAsync(new EventStreamAddress("test", "reactors", id.ToString()), 0,
            values.Select(value => Committed(new ValueChanged(value), id, (ulong)value)).ToArray());
        return store;
    }

    /// <summary>Startup, ordinary idle passes and takeover only read the stored cursor.</summary>
    [Fact]
    public async Task ShouldSaveOnceGivenOneSuccessfulBatchAndIdleSuccessor()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var checkpoints = new RecordingCheckpointStore();
        var identity = new CheckpointIdentity("standalone", Source);
        var handler = new RecordingSingleReactor();
        var reactor = TestProcessors.Reactor(handler, checkpoints, Source, identity.ComponentName);
        var events = await StoreValuesAsync(1, 2, 3, 4, 5);

        // Act
        var startup = await checkpoints.LoadAsync(identity, ct);
        var committed = await new ReactorRunner(events).RunAsync(reactor, startup, ct: ct);
        var progress = await checkpoints.LoadAsync(identity, ct);
        var resumed = await new ReactorRunner(events).RunAsync(reactor, progress, ct: ct);

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start, startup);
        Assert.Equal(committed, resumed);
        Assert.Equal([1UL, 2UL, 3UL, 4UL, 5UL], handler.AggregateVersions);
        Assert.Equal(committed.Cursor.ToString(), Assert.Single(checkpoints.SavedCursors));
    }

    /// <summary>A lost reply requires reloading the saved cursor before another invocation.</summary>
    [Fact]
    public async Task ShouldResumeAtCommittedCursorGivenLostSaveResponse()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = await StoreValuesAsync(1, 2);
        var checkpoints = new RecordingCheckpointStore { LoseReply = true };
        var handler = new RecordingSingleReactor();
        var reactor = TestProcessors.Reactor(handler, checkpoints, Source, "lost-reply");
        var runner = new ReactorRunner(events);
        var identity = new CheckpointIdentity(reactor.Name, reactor.Pattern);

        // Act
        var failure = await Record.ExceptionAsync(() =>
            runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: ct).AsTask());
        var saved = await checkpoints.LoadAsync(identity, ct);
        var resumed = await runner.RunAsync(reactor, saved, ct: ct);

        // Assert
        var diagnostic = Assert.IsType<ProcessorFailureException>(failure);
        Assert.Equal(ProcessorFailureStage.Committing, diagnostic.Stage);
        Assert.IsType<IOException>(diagnostic.InnerException);
        Assert.True(diagnostic.CommitOutcomeUnknown);
        Assert.Equal(await events.CursorAfterAsync(Source, 2), saved.Cursor);
        Assert.Equal(saved, resumed);
        Assert.Equal([1UL, 2UL], handler.AggregateVersions);
        Assert.Single(checkpoints.SavedCursors);
    }

    sealed class RecordingCheckpointStore : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        internal bool LoseReply { get; init; }
        ProjectionCheckpoint _checkpoint;

        public List<string> SavedCursors { get; } = [];

        public ValueTask<ProjectionCheckpoint> LoadAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        ) => ValueTask.FromResult(_checkpoint);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            _checkpoint = checkpoint;
            SavedCursors.Add(checkpoint.Cursor.ToString());
            return ValueTask.CompletedTask;
        }

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();

            if (_checkpoint != expected)
                throw new ProjectionConcurrencyException("stale checkpoint");

            _checkpoint = checkpoint;
            SavedCursors.Add(checkpoint.Cursor.ToString());
            return LoseReply
                ? ValueTask.FromException(new IOException("reply lost"))
                : ValueTask.CompletedTask;
        }
    }

    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "reactors");

    static Reactor Host(TestReactor handler) => TestProcessors.Reactor(handler, new InMemoryProjectionCheckpointStore(),
        TestReactor.Source, TestReactor.Name);

    internal sealed class RecordingBatchReactor : IBatchReactorHandler<ValueChanged>
    {
        public List<ulong> AggregateVersions { get; } = [];
        public List<int> BatchSizes { get; } = [];

        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<ValueChanged>> contexts, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            BatchSizes.Add(contexts.Count);
            AggregateVersions.AddRange(contexts.Select(context => context.Source.Event.Metadata.AggregateVersion));
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class RecordingSingleReactor : IReactorHandler<ValueChanged>
    {
        public ulong? FailOnVersion { get; set; }
        public List<ulong> AggregateVersions { get; } = [];
        public List<Uuid> EffectIds { get; } = [];

        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            var version = context.Source.Event.Metadata.AggregateVersion;
            AggregateVersions.Add(version);
            EffectIds.Add(context.CreateEffectId("record"));
            return ValueTask.FromResult(version == FailOnVersion
                ? Result.Failure(RequestError.Validation("Effect failed"))
                : Result.Success);
        }
    }

    internal sealed class ActorIsolationReactor : IReactorHandler<ValueChanged>
    {
        public List<bool> SawMutation { get; } = [];

        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            var actor = context.Actor;
            SawMutation.Add(actor.HasClaim("mutation", "first"));
            ((ClaimsIdentity)actor.Identity!).AddClaim(new Claim("mutation", "first"));
            return ValueTask.FromResult(Result.Success);
        }
    }
}
