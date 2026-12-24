using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>
///     Verifies generated projector dispatch.
/// </summary>
public sealed class ProjectorTests
{
    /// <summary>A stop between handlers rolls back the batch and leaves the remaining events for replay.</summary>
    [Fact]
    public async Task ShouldStopDispatchingGivenCancellationDuringSingleEventProjection()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        var events = new InMemoryEventStore();
        await events.AppendAsync(stream, 0, [
            Committed(new ValueChanged(1), id, 1),
            Committed(new ValueChanged(2), id, 2)
        ], ct);
        var store = new InMemoryProjectionStore();
        var handler = new CancelingProjector(stop);
        var projector = TestProcessors.Projector(handler, store, EventStreamPattern.ForPattern("test", "projectors"), "cancel");
        var runner = new ProjectorRunner(events);

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(projector, ProjectionCheckpoint.Start, ct: stop.Token).AsTask());

        // Assert
        Assert.Equal(stop.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadCheckpointAsync(projector.Identity, ct));
        Assert.Equal([1], handler.Values);
    }

    internal sealed class CancelingProjector(CancellationTokenSource stop) : IProjectorHandler<ValueChanged>
    {
        internal List<int> Values { get; } = [];

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            Values.Add(context.Trigger.Value);
            stop.Cancel();
            return ValueTask.FromResult(Result.Success);
        }
    }

    /// <summary>A reused offset cannot turn an in-memory skip into evidence that the replacement was handled.</summary>
    [Fact]
    public async Task ShouldRejectResumeGivenChangedSkippedSourceRecord()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        var original = new InMemoryEventStore();
        var replacement = new InMemoryEventStore();
        await original.AppendAsync(stream, 0, [Committed(new ValueAudited("original"), id, 1)], ct);
        await replacement.AppendAsync(stream, 0, [
            Committed(new ValueChanged(42), id, 1),
            Committed(new ValueIncremented(1), id, 2)
        ], ct);
        var target = new RecordingProjectionTarget();
        var projector = TestProcessors.CreateTestProjector(target);
        var options = new ProjectionRunOptions { Scan = new ProjectionScan() };
        var skipped = await new ProjectorRunner(original).RunPassAsync(projector, ProjectionCheckpoint.Start, options, ct);

        // Act
        var error = await Record.ExceptionAsync(() => new ProjectorRunner(replacement)
            .RunPassAsync(projector, skipped.Checkpoint, options, ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Equal(ProjectionCheckpoint.Start, failure.Checkpoint);
        Assert.Contains("skipped source record", Assert.IsType<InvalidOperationException>(failure.InnerException).Message,
            StringComparison.Ordinal);
        Assert.Empty(target.Contexts);
        Assert.Equal(0, target.Projection.HandlerCount);
    }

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
        var context = new ProjectorContext(new CheckpointIdentity(projector.Name, projector.Pattern));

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
        var result = await runner.RunPassAsync(projector, new ProjectionCheckpoint(new EventCursor("1")),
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
            new ProjectorContext(new CheckpointIdentity(projector.Name, projector.Pattern)), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, projection.Value);
        Assert.Equal(0, projection.HandlerCount);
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
