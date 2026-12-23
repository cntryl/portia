namespace Cntryl.Portia;

/// <summary>A journaled single-event reactor commits batches, and isolates an event that fails inside one.</summary>
public sealed class OperationalReactorBatchingTests
{
    static readonly OperationalTarget Target = new("batched-reactor", "stream://test/batched/*", OperationalScope.Global);

    static readonly OperationalProcessingSettings Settings = new(512, 4096, 2, TimeSpan.TicksPerMillisecond,
        TimeSpan.TicksPerSecond);

    readonly InMemoryEventStore _events = new();
    readonly Uuid _aggregate = Uuid.CreateVersion4();
    readonly BatchedControl _control = new();
    readonly MemoryOperationalStore _journal = new();

    /// <summary>Measures committed state transitions through idle, success and reassignment.</summary>
    [Fact]
    public async Task ShouldMeasureCheckpointCostGivenWorkAndReassignment()
    {
        // Arrange
        var session = await AcquireAsync();
        var startup = _journal.Writes;

        // Act
        _ = await DrainAsync(session);
        var idle = _journal.Writes;
        await AppendAsync(1, 5);
        _ = await DrainAsync(session);
        var committed = _journal.Writes;
        var successor = await AcquireAsync();
        var checkpoint = await DrainAsync(successor);

        // Assert
        Assert.Equal(await TailAsync(), checkpoint);
        Assert.Equal(5, _control.Handled.Count);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"startup={startup}, idle={idle - startup}, batch={committed - idle}, takeover={_journal.Writes - committed}");
        Assert.True(committed > idle);
    }

    /// <summary>One attempt covers a backlog, so its journal cost does not depend on the number of events.</summary>
    [Fact]
    public async Task ShouldCommitOneAttemptGivenBacklog()
    {
        // Arrange
        await AppendAsync(1, 5);
        var session = await AcquireAsync();

        // Act
        var checkpoint = await DrainAsync(session);

        // Assert
        Assert.Equal(await TailAsync(), checkpoint);
        Assert.Equal([1, 2, 3, 4, 5], _control.Handled);
        var attempt = Assert.Single(session.State.Attempts);
        Assert.Equal(OperationalAttemptOutcomes.Committed, attempt.Outcome);
        Assert.Equal(5, attempt.Sources.Count);
    }

    /// <summary>The configured batch size bounds each attempt.</summary>
    [Fact]
    public async Task ShouldBoundEachAttemptGivenConfiguredBatchSize()
    {
        // Arrange
        await AppendAsync(1, 5);
        var session = await AcquireAsync();

        // Act
        _ = await DrainAsync(session, new ProjectionRunOptions { MaxBatchSize = 2 });

        // Assert
        Assert.Equal([2, 2, 1], session.State.Attempts.Select(attempt => attempt.Sources.Count));
    }

    /// <summary>Events around a permanent failure commit, and the block and its repair name only that event.</summary>
    [Fact]
    public async Task ShouldBlockOnlyTheFailingEventGivenPermanentFailureInsideBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(1, 5);
        _control.Failure = value => value == 3 ? RequestError.Validation("refused") : null;
        var session = await AcquireAsync();

        // Act
        var error = await Record.ExceptionAsync(() => DrainAsync(session));

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal([1, 2, 3, 1, 2, 3], _control.Handled);
        Assert.Equal(3, _control.Effects.Count);
        Assert.Collection(session.State.Attempts,
            batch =>
            {
                Assert.Equal(OperationalAttemptOutcomes.Failed, batch.Outcome);
                Assert.Equal(5, batch.Sources.Count);
            },
            first => Assert.Equal(OperationalAttemptOutcomes.Committed, first.Outcome),
            second => Assert.Equal(OperationalAttemptOutcomes.Committed, second.Outcome),
            blocked =>
            {
                Assert.Equal(OperationalAttemptOutcomes.Failed, blocked.Outcome);
                Assert.Equal(failure.FirstSource!.Event.Metadata.EventId.ToString(), Assert.Single(blocked.Sources).EventId);
                Assert.Equal(blocked.Id, session.State.Block!.AttemptId);
            });
        Assert.Equal(1, session.State.ConsecutiveFailures);
        var api = new PortiaOperations(TestOperationalAuthorizer.Configuration(), _journal, new OperationalOptions(),
            new EmptyApplicationTopology(), new TestOperationalAuthorizer(), null);
        var plan = await api.PreviewRepairAsync(TestOperationalAuthorizer.AdministratorActor(true), Target, ct);
        Assert.Equal(RepairActions.Retry, plan.Action);
        Assert.Equal(session.State.Attempts[^1].Sources, plan.Sources);
    }

    /// <summary>A later owner keeps isolating the failed batch, then returns to batching new events.</summary>
    [Fact]
    public async Task ShouldFinishFailedBatchOneEventAtATimeGivenYieldAndNewOwner()
    {
        // Arrange
        await AppendAsync(1, 4);
        var failures = 0;
        _control.Failure = value => value == 3 && failures++ == 0 ? RequestError.Unavailable("offline") : null;
        var first = await AcquireAsync();
        var yielding = new ProjectionRunOptions { ShouldYield = static () => true };
        _ = await PassAsync(first, yielding);
        _ = await PassAsync(first, yielding);
        await AppendAsync(5, 3);
        var second = await AcquireAsync();

        // Act
        var checkpoint = await DrainAsync(second);

        // Assert
        Assert.Equal(await TailAsync(), checkpoint);
        Assert.Equal([1, 2, 3, 1, 2, 3, 4, 5, 6, 7], _control.Handled);
        Assert.Equal(7, _control.Effects.Count);
        Assert.Equal([4, 1, 1, 1, 1, 3], second.State.Attempts.Select(attempt => attempt.Sources.Count));
        Assert.Null(second.State.Block);
        Assert.Equal(0, second.State.ConsecutiveFailures);
    }

    /// <summary>Recovery replays an interrupted batch exactly before a failure inside it can isolate an event.</summary>
    [Fact]
    public async Task ShouldReplayWholeBatchBeforeIsolatingGivenInterruptedAttempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(1, 3);
        var interrupted = await AcquireAsync();
        var records = await _events.ReadAsync(Target.Identity.Pattern, EventCursor.Start, ct).ToArrayAsync(ct);
        _ = await interrupted.BeginAsync(records, ProjectionCheckpoint.Start, ct);
        await AppendAsync(4, 1);
        var failures = 0;
        _control.Failure = value => value == 2 && failures++ == 0 ? RequestError.Unavailable("offline") : null;
        var replacement = await AcquireAsync();

        // Act
        var checkpoint = await DrainAsync(replacement);

        // Assert
        Assert.Equal(await TailAsync(), checkpoint);
        Assert.Equal([1, 2, 1, 2, 3, 4], _control.Handled);
        Assert.Equal([3, 3, 1, 1, 1, 1], replacement.State.Attempts.Select(attempt => attempt.Sources.Count));
        Assert.Equal(OperationalAttemptOutcomes.Interrupted, replacement.State.Attempts[0].Outcome);
        Assert.Equal(OperationalAttemptOutcomes.Failed, replacement.State.Attempts[1].Outcome);
    }

    /// <summary>An attempt that a 0.26.0 worker left on one event is replayed alone before batching starts.</summary>
    [Fact]
    public async Task ShouldReplayOneEventThenBatchGivenInterruptedSingleEventAttempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(1, 4);
        var interrupted = await AcquireAsync();
        var record = await _events.ReadAsync(Target.Identity.Pattern, EventCursor.Start, ct).FirstAsync(ct);
        _ = await interrupted.BeginAsync([record], ProjectionCheckpoint.Start, ct);
        var replacement = await AcquireAsync();

        // Act
        var replayed = await PassAsync(replacement);
        var checkpoint = await DrainAsync(replacement);

        // Assert
        Assert.Equal(1, replayed.EventsProcessed);
        Assert.Equal(await TailAsync(), checkpoint);
        Assert.Equal([1, 2, 3, 4], _control.Handled);
        Assert.Equal([1, 1, 3], replacement.State.Attempts.Select(attempt => attempt.Sources.Count));
        Assert.Null(replacement.State.Block);
    }

    /// <summary>A fatal failure blocks its whole batch, and the approved repair replays exactly that batch.</summary>
    [Fact]
    public async Task ShouldRepairWholeBatchGivenFatalFailureInsideIt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(1, 3);
        _control.Failure = value => value == 2 ? throw new SyntheticFatalException() : null;
        var session = await AcquireAsync();
        var fatal = await Record.ExceptionAsync(() => PassAsync(session));
        var api = new PortiaOperations(TestOperationalAuthorizer.Configuration(), _journal, new OperationalOptions(),
            new EmptyApplicationTopology(), new TestOperationalAuthorizer(), null);
        var actor = TestOperationalAuthorizer.AdministratorActor(true);
        var plan = await api.PreviewRepairAsync(actor, Target, ct);
        _ = await api.ApproveRepairAsync(actor, Target, plan.Id, ct);
        _ = await api.ExecuteRepairAsync(actor, Target, plan.Id, ct);
        _control.Failure = static _ => null;

        // Act
        var checkpoint = await DrainAsync(session);

        // Assert
        _ = Assert.IsType<ProcessorFailureException>(fatal);
        Assert.Equal(3, plan.Sources.Count);
        Assert.Equal(await TailAsync(), checkpoint);
        Assert.Equal([3, 3], session.State.Attempts.Select(attempt => attempt.Sources.Count));
        Assert.Null(session.State.Block);
        Assert.Equal(OperationalRepairStatuses.Committed, (await api.VerifyRepairAsync(actor, Target, plan.Id, ct)).Status);
    }

    /// <summary>A failed batch expires with other history once its last event has committed.</summary>
    [Fact]
    public async Task ShouldExpireFailedBatchGivenItsEventsCommittedSeparately()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(1, 3);
        var failures = 0;
        _control.Failure = value => value == 2 && failures++ == 0 ? RequestError.Unavailable("offline") : null;
        var session = await AcquireAsync();
        _ = await PassAsync(session);
        var options = new OperationalOptions();
        var expired = DateTimeOffset.UtcNow + options.CompletedRecordRetention + TimeSpan.FromDays(1);
        var unresolved = OperationalSession.Retain(session.State, options, expired);
        _ = await DrainAsync(session);

        // Act
        var retained = OperationalSession.Retain((await _journal.ReadAsync(Target, ct))!, options, expired);

        // Assert
        Assert.Equal(3, Assert.Single(unresolved.Attempts).Sources.Count);
        Assert.Empty(retained.Attempts);
    }

    async Task AppendAsync(int first, int count) =>
        await _events.AppendAsync(new EventStreamAddress("test", "batched", _aggregate.ToString()), (ulong)first - 1,
            [.. Enumerable.Range(first, count).Select(value =>
                DomainEventSeed.Attach(new ValueChanged(value), _aggregate, (ulong)value))],
            TestContext.Current.CancellationToken);

    async Task<ProjectionCheckpoint> TailAsync() =>
        new(await _events.GetTailCursorAsync(Target.Identity.Pattern, TestContext.Current.CancellationToken));

    async Task<OperationalSession> AcquireAsync()
    {
        var session = new OperationalSession(_journal, new OperationalOptions(), TimeProvider.System);
        await session.AcquireAsync(Target, ProcessorKinds.Reactor, Settings, null, TestContext.Current.CancellationToken);
        return session;
    }

    async Task<ProjectionCheckpoint> DrainAsync(OperationalSession session, ProjectionRunOptions? options = null)
    {
        ProjectionPassResult pass;

        do
        {
            pass = await PassAsync(session, options);
        } while (pass.ContinueImmediately);

        return pass.Checkpoint;
    }

    // One hosted pass: reload progress, honor recovery bounds, run, then settle the journal.
    async Task<ProjectionPassResult> PassAsync(OperationalSession session, ProjectionRunOptions? options = null)
    {
        var ct = TestContext.Current.CancellationToken;
        session.BeginPass();
        var checkpoint = await _journal.LoadAsync(Target.Identity, ct);
        Assert.True(await session.PrepareAsync(checkpoint, ct));
        var reactor = TestProcessors.Reactor(new BatchedReactor(_control), _journal, Target.Identity.Pattern, Target.Processor);
        reactor.BindWorkload(new WorkloadIdentity(Target.Processor), Target.Processor);
        var pass = await new ReactorRunner(_events).ExecutePassAsync(session, reactor, checkpoint,
            session.BoundOptions(options ?? ProjectionRunOptions.Default), ct: ct);
        await session.PassSucceededAsync(ct);
        return pass;
    }

    sealed class SyntheticFatalException() : AccessViolationException();

    internal sealed class BatchedControl
    {
        internal List<int> Handled { get; } = [];
        internal HashSet<Uuid> Effects { get; } = [];
        internal Func<int, RequestError?> Failure { get; set; } = static _ => null;
    }

    internal sealed class BatchedReactor(BatchedControl control) : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            control.Handled.Add(context.Trigger.Value);
            _ = control.Effects.Add(context.CreateEffectId("effect"));
            return ValueTask.FromResult(control.Failure(context.Trigger.Value) is { } error
                ? Result.Failure(error) : Result.Success);
        }
    }
}
