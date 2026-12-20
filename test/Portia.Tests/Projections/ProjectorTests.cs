using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>
///     Verifies generated projector dispatch.
/// </summary>
public sealed class ProjectorTests
{
    /// <summary>
    ///     Verifies that multiple async handlers share one batch-scoped projection.
    /// </summary>
    [Fact]
    public async Task ShouldDispatchHandlersGivenSameProjection()
    {
        // Arrange
        var projector = TestProcessors.CreateTestProjector(new RecordingProjectionTarget());
        var projection = ((ITestProjectionRepository)projector.Store).Projection;
        var stream = new EventStreamAddress("test", "projectors", "one");
        var first = Committed(new ValueChanged(40), 1);
        var second = Committed(new ValueIncremented(2), 2);
        var context = new ProjectionWriteBatch(new CheckpointIdentity(projector.Name, projector.Pattern));

        await projector.ProjectAsync([new DomainEventRecord(stream, first, 0, new EventCursor("1"))], context, TestContext.Current.CancellationToken);

        // Act
        await projector.ProjectAsync([new DomainEventRecord(stream, second, 1, new EventCursor("2"))], context,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(42, projection.Value);
        Assert.Equal(2, projection.HandlerCount);
        Assert.Equal(1, projection.LoadCount);
    }

    /// <summary>
    ///     Verifies trickle and rebuild execution use the same bounded batch pipeline.
    /// </summary>
    [Fact]
    public async Task ShouldCommitBoundedBatchesAndAdvanceCheckpointGivenRun()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [
            Committed(new ValueChanged(40), id, 1),
            Committed(new ValueIncremented(1), id, 2),
            Committed(new ValueIncremented(1), id, 3)
        ], TestContext.Current.CancellationToken);
        var target = new RecordingProjectionTarget();
        var projector = TestProcessors.CreateTestProjector(target, generation: "rebuild-1");
        var runner = new ProjectorRunner(store);

        // Act
        var checkpoint = await runner.RunAsync(
            projector,
            ProjectionCheckpoint.Start,
            new ProjectionRunOptions { MaxBatchSize = 2 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(42, target.Projection.Value);
        Assert.Equal(await store.CursorAfterAsync(projector.Pattern, 3), checkpoint.Cursor);
        Assert.Equal([await store.CursorAfterAsync(projector.Pattern, 2), await store.CursorAfterAsync(projector.Pattern, 3)], target.CommittedCursors);
        Assert.All(target.Contexts, context => Assert.True(context.IsRebuild));
    }

    /// <summary>A pass stops at its record budget and resumes from the returned checkpoint.</summary>
    [Fact]
    public async Task ShouldBoundPassAndResumeGivenPassBudgetWithoutReadAhead()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [
            Committed(new ValueChanged(40), id, 1),
            Committed(new ValueIncremented(1), id, 2),
            Committed(new ValueIncremented(1), id, 3)
        ], TestContext.Current.CancellationToken);
        var target = new RecordingProjectionTarget();
        var projector = TestProcessors.CreateTestProjector(target);
        var runner = new ProjectorRunner(store);
        var options = new ProjectionRunOptions { MaxBatchSize = 8, MaxEventsPerPass = 2 };

        var first = await runner.RunAsync(projector, ProjectionCheckpoint.Start, options, TestContext.Current.CancellationToken);

        // Act
        var second = await runner.RunAsync(projector, first, options, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(await store.CursorAfterAsync(projector.Pattern, 2), first.Cursor);
        Assert.Equal(await store.CursorAfterAsync(projector.Pattern, 3), second.Cursor);
        Assert.Equal([await store.CursorAfterAsync(projector.Pattern, 2), await store.CursorAfterAsync(projector.Pattern, 3)], target.CommittedCursors);
        Assert.Equal(3, target.Projection.HandlerCount);
    }

    /// <summary>A pass commits its full batches and its budget-limited partial batch.</summary>
    [Fact]
    public async Task ShouldCommitPartialBatchAndResumeGivenNonDivisiblePassBudget()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [
            Committed(new ValueChanged(1), id, 1),
            Committed(new ValueIncremented(1), id, 2),
            Committed(new ValueIncremented(1), id, 3),
            Committed(new ValueIncremented(1), id, 4),
            Committed(new ValueIncremented(1), id, 5),
            Committed(new ValueIncremented(1), id, 6)
        ], TestContext.Current.CancellationToken);
        var target = new RecordingProjectionTarget();
        var projector = TestProcessors.CreateTestProjector(target);
        var runner = new ProjectorRunner(store);
        var options = new ProjectionRunOptions { MaxBatchSize = 3, MaxEventsPerPass = 5 };

        var first = await runner.RunAsync(projector, ProjectionCheckpoint.Start, options, TestContext.Current.CancellationToken);

        // Act
        var second = await runner.RunAsync(projector, first, options, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(await store.CursorAfterAsync(projector.Pattern, 5), first.Cursor);
        Assert.Equal(await store.CursorAfterAsync(projector.Pattern, 6), second.Cursor);
        Assert.Equal([await store.CursorAfterAsync(projector.Pattern, 3), await store.CursorAfterAsync(projector.Pattern, 5), await store.CursorAfterAsync(projector.Pattern, 6)], target.CommittedCursors);
        Assert.Equal(6, target.Projection.HandlerCount);
    }

    /// <summary>A full pass that cannot advance its checkpoint must not request a hot retry.</summary>
    [Fact]
    public async Task ShouldNotContinueImmediatelyGivenBudgetExhaustionWithNoProgress()
    {
        // Arrange
        var stream = new EventStreamAddress("test", "projectors", "stale");
        var record = new DomainEventRecord(stream, Committed(new ValueChanged(40), 1), 0, new EventCursor("1"));
        var runner = new ProjectorRunner(new StaleOffsetEventReader(record));
        var projector = TestProcessors.CreateTestProjector(new RecordingProjectionTarget());

        // Act
        var result = await runner.RunPassAsync(null, projector, new ProjectionCheckpoint(new EventCursor("1")),
            new ProjectionRunOptions { MaxEventsPerPass = 1 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.ContinueImmediately);
        Assert.Equal("1", result.Checkpoint.Cursor.ToString());
    }

    /// <summary>Non-positive pass budgets are rejected before enumeration.</summary>
    [Fact]
    public async Task ShouldRejectPassBudgetGivenNonPositiveBudget()
    {
        // Arrange
        var runner = new ProjectorRunner(new InMemoryEventStore());

        // Act
        var projector = TestProcessors.CreateTestProjector(new RecordingProjectionTarget());

        // Assert
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.RunAsync(projector,
            ProjectionCheckpoint.Start, new ProjectionRunOptions { MaxEventsPerPass = 0 }, TestContext.Current.CancellationToken).AsTask());
    }

    /// <summary>
    ///     Verifies that an unhandled event type is silently skipped, not an error — a projector's
    ///     pattern is expected to span more than it handles, and filtering by event type (its
    ///     handler interfaces) is exactly how that's supposed to work.
    /// </summary>
    [Fact]
    public async Task ShouldSkipEventGivenUnhandledEventType()
    {
        // Arrange
        var projector = TestProcessors.CreateTestProjector(new RecordingProjectionTarget());
        var projection = ((ITestProjectionRepository)projector.Store).Projection;
        var stream = new EventStreamAddress("test", "projectors", "one");
        var ev = Committed(new ValueAudited("unhandled"), 1);

        // Act
        await projector.ProjectAsync([new DomainEventRecord(stream, ev, 0, new EventCursor("1"))],
            new ProjectionWriteBatch(new CheckpointIdentity(projector.Name, projector.Pattern)), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, projection.Value);
        Assert.Equal(0, projection.HandlerCount);
    }

    /// <summary>A canceled handler cannot commit its staged model or checkpoint.</summary>
    [Fact]
    public async Task ShouldDiscardModelAndCheckpointGivenHandlerCancelsDuringBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stream = new EventStreamAddress("test", "projectors", "cancel");
        var events = new InMemoryEventStore();
        await events.AppendAsync(stream, 0, [Committed(new ValueChanged(12), 1)], ct);
        var identity = new CheckpointIdentity("cancel", EventStreamPattern.ForPattern(stream.Realm, stream.Area));
        var store = new CancelableProjectionStore();
        var handler = new CancelingProjector(store.Set, cancel);
        var projector = ProjectorDispatch<CancelingProjector>.Create(handler, store, identity);
        var runner = new ProjectorRunner(events);

        // Act
        var failure = await Record.ExceptionAsync(() =>
            runner.RunAsync(projector, ProjectionCheckpoint.Start, ct: cancel.Token).AsTask());

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(0, store.Value);
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadCheckpointAsync(identity, ct));
    }

    sealed class CancelableProjectionStore : InMemoryProjectionStore
    {
        public int Value { get; private set; }

        internal void Set(ProjectionWriteBatch batch, int value)
        {
            var previous = Value;
            StageWrite(batch, () => Value = value, () => Value = previous);
        }
    }

    internal sealed class CancelingProjector(Action<ProjectionWriteBatch, int> stage, CancellationTokenSource cancel) : IProjectorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            stage(context.Batch, context.Trigger.Value);
            cancel.Cancel();
            return ValueTask.FromResult(Result.Success);
        }
    }

    static T Committed<T>(T ev, ulong aggregateVersion)
        where T : DomainEvent
        => Committed(ev, Uuid.CreateVersion4(), aggregateVersion);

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

    sealed class StaleOffsetEventReader(DomainEventRecord record) : IDomainEventReader
    {
        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset = 0,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return record;
        }
    }
}
