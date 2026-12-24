namespace Cntryl.Portia;

/// <summary>A failure keeps the progress of the events handled before it, and names only the event that failed.</summary>
public sealed class ReactorPartialProgressTests
{
    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "reactors");
    static readonly CheckpointIdentity Identity = new("partial", Source);

    readonly InMemoryEventStore _events = new();
    readonly SwitchableCheckpointStore _checkpoints = new();
    readonly List<int> _handled = [];
    readonly List<int> _batchSizes = [];
    Func<int, Result> _outcome = static _ => Result.Success;

    /// <summary>Full reads must anchor the exact last saved event, including a prefix saved after failure.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectResumeGivenReplacedFullReadCheckpointEvent(bool partial)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "reactors", id.ToString());
        var first = DomainEventSeed.Attach(new ValueChanged(1), id, 1);
        var second = DomainEventSeed.Attach(new ValueChanged(2), id, 2);
        var third = DomainEventSeed.Attach(new ValueChanged(3), id, 3);
        await _events.AppendAsync(stream, 0, [first, second, third], ct);
        var replacement = new ReusedOffsetReader(_events, DomainEventSeed.Attach(new ValueChanged(20), id, 2));
        var checkpoints = new FitzKvCheckpointStore(new FakeKvClient(), "kv://test/reactor/progress");
        var reactor = TestProcessors.Reactor(new SingleHandler(this), checkpoints, Source, Identity.ComponentName);
        var runner = new ReactorRunner(_events);
        _outcome = value => partial && value == 3 ? Result.Failure(RequestError.Unavailable("offline")) : Result.Success;
        var options = new ProjectionRunOptions { MaxEventsPerPass = partial ? 3 : 2 };

        // Act
        var initial = await Record.ExceptionAsync(() => runner.RunPassAsync(reactor, ProjectionCheckpoint.Start, options, ct).AsTask());
        var saved = await checkpoints.LoadAsync(Identity, ct);
        _outcome = static _ => Result.Success;
        var error = await Record.ExceptionAsync(() => new ReactorRunner(replacement).RunAsync(reactor, saved, ct: ct).AsTask());

        // Assert
        if (partial)
            Assert.Equal(ProcessorFailureStage.Handling, Assert.IsType<ProcessorFailureException>(initial).Stage);
        else
            Assert.Null(initial);

        Assert.Equal(await _events.CursorAfterAsync(Source, 2), saved.Cursor);
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Equal(saved, failure.Checkpoint);
        Assert.Contains("source record", Assert.IsType<InvalidOperationException>(failure.InnerException).Message,
            StringComparison.Ordinal);
        Assert.Equal(saved, await checkpoints.LoadAsync(Identity, ct));
        Assert.Equal(partial ? [1, 2, 3] : [1, 2], _handled);
    }

    /// <summary>Failure or cancellation between filtered groups leaves the whole page retryable.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReplayWholePageGivenInterruptedFilteredGroups(bool cancel)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var id = Uuid.CreateVersion4();
        await _events.AppendAsync(new EventStreamAddress("test", "reactors", id.ToString()), 0, [
            DomainEventSeed.Attach(new ValueChanged(1), id, 1),
            DomainEventSeed.Attach(new ValueAudited("gap"), id, 2),
            DomainEventSeed.Attach(new ValueChanged(3), id, 3),
            DomainEventSeed.Attach(new ValueChanged(4), id, 4),
            DomainEventSeed.Attach(new ValueAudited("tail"), id, 5)
        ], ct);
        var checkpoints = new FitzKvCheckpointStore(new FakeKvClient(), "kv://test/reactor/progress");
        var reactor = TestProcessors.Reactor(new BatchHandler(this), checkpoints, Source, Identity.ComponentName);
        var runner = new ReactorRunner(new PagedSource(_events));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _outcome = value =>
        {
            if (cancel && value == 1)
                stop.Cancel();

            return value == 3 ? Result.Failure(RequestError.Unavailable("offline")) : Result.Success;
        };

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: stop.Token).AsTask());
        var saved = await checkpoints.LoadAsync(Identity, ct);
        _outcome = static _ => Result.Success;
        var completed = await runner.RunAsync(reactor, saved, ct: ct);

        // Assert
        if (cancel)
        {
            Assert.Equal(stop.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
        }
        else
        {
            var failure = Assert.IsType<ProcessorFailureException>(error);
            Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
            Assert.Equal(saved, failure.Checkpoint);
        }

        Assert.Equal(ProjectionCheckpoint.Start, saved);
        Assert.Equal(await _events.CursorAfterAsync(Source, 5), completed.Cursor);
        Assert.Equal(completed, await checkpoints.LoadAsync(Identity, ct));
        Assert.Equal(cancel ? [1, 1, 3, 4] : [1, 3, 4, 1, 3, 4], _handled);
        Assert.Equal(cancel ? [1, 1, 2] : [1, 2, 1, 2], _batchSizes);
    }

    /// <summary>Unmatched records count toward the safe prefix, including the record before a failed effect.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldSaveLastScannedPositionGivenUnmatchedFullReadTail(bool fail)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "reactors", id.ToString());
        var skipped = DomainEventSeed.Attach(new ValueAudited("unrelated"), id, 2);
        await _events.AppendAsync(stream, 0, [
            DomainEventSeed.Attach(new ValueChanged(1), id, 1), skipped,
            DomainEventSeed.Attach(new ValueChanged(3), id, 3)
        ], ct);
        var checkpoints = new FitzKvCheckpointStore(new FakeKvClient(), "kv://test/reactor/progress");
        var reactor = TestProcessors.Reactor(new SingleHandler(this), checkpoints, Source, Identity.ComponentName);
        var runner = new ReactorRunner(_events);
        _outcome = value => fail && value == 3 ? Result.Failure(RequestError.Unavailable("offline")) : Result.Success;

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunPassAsync(reactor, ProjectionCheckpoint.Start,
            new ProjectionRunOptions { MaxEventsPerPass = fail ? 3 : 2 }, ct).AsTask());
        var saved = await checkpoints.LoadAsync(Identity, ct);
        var receipt = await ((IReactionCheckpointSourceStore)checkpoints).ReadCheckpointSourceAsync(Identity, saved, ct);
        _outcome = static _ => Result.Success;
        var completed = await runner.RunAsync(reactor, saved, ct: ct);

        // Assert
        if (fail)
            Assert.Equal(saved, Assert.IsType<ProcessorFailureException>(error).Checkpoint);
        else
            Assert.Null(error);

        Assert.Equal(await _events.CursorAfterAsync(Source, 2), saved.Cursor);
        Assert.Equal(new DomainEventPosition(stream, 1, skipped.Metadata.EventId), receipt);
        Assert.Equal(await _events.CursorAfterAsync(Source, 3), completed.Cursor);
        Assert.Equal(fail ? [1, 3, 3] : [1, 3], _handled);
    }

    /// <summary>The events before the failure are not handled again by the retry.</summary>
    [Fact]
    public async Task ShouldRetryOnlyFromFailedEventGivenSingleEventHandler()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(5);
        _outcome = static value => value == 3 ? Result.Failure(RequestError.Unavailable("offline")) : Result.Success;
        var reactor = TestProcessors.Reactor(new SingleHandler(this), _checkpoints, Source, Identity.ComponentName);
        var runner = new ReactorRunner(_events);

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start, 512, ct).AsTask());
        var saved = await _checkpoints.LoadAsync(Identity, ct);
        _outcome = static _ => Result.Success;
        var completed = await runner.RunAsync(reactor, saved, 512, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(await _events.CursorAfterAsync(Source, 2), saved.Cursor);
        Assert.Equal(saved, failure.Checkpoint);
        Assert.Equal(3UL, failure.FirstSource!.Event.Metadata.AggregateVersion);
        Assert.Same(failure.FirstSource, failure.LastSource);
        Assert.Equal(await _events.CursorAfterAsync(Source, 5), completed.Cursor);
        Assert.Equal([1, 2, 3, 3, 4, 5], _handled);
    }

    /// <summary>A batch handler answers for all of its events, so none of them count as handled.</summary>
    [Fact]
    public async Task ShouldRetryWholeBatchGivenBatchHandler()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(3);
        _outcome = static value => value == 3 ? Result.Failure(RequestError.Unavailable("offline")) : Result.Success;
        var reactor = TestProcessors.Reactor(new BatchHandler(this), _checkpoints, Source, Identity.ComponentName);

        // Act
        var error = await Record.ExceptionAsync(() => new ReactorRunner(_events)
            .RunAsync(reactor, ProjectionCheckpoint.Start, 512, ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProjectionCheckpoint.Start, await _checkpoints.LoadAsync(Identity, ct));
        Assert.Equal(ProjectionCheckpoint.Start, failure.Checkpoint);
        Assert.Equal(1UL, failure.FirstSource!.Event.Metadata.AggregateVersion);
        Assert.Equal(3UL, failure.LastSource!.Event.Metadata.AggregateVersion);
    }

    /// <summary>A filtered page saves progress at the last handled event, not at the page's end, so nothing is skipped.</summary>
    [Fact]
    public async Task ShouldRetryOnlyFromFailedEventGivenFilteredPage()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(5);
        var checkpoints = new FitzKvCheckpointStore(new FakeKvClient(), "kv://test/reactor/progress");
        _outcome = static value => value == 3 ? Result.Failure(RequestError.Unavailable("offline")) : Result.Success;
        var reactor = TestProcessors.Reactor(new SingleHandler(this), checkpoints, Source, Identity.ComponentName);
        var source = new PagedSource(_events);
        var runner = new ReactorRunner(source);

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start, 512, ct).AsTask());
        var saved = await checkpoints.LoadAsync(Identity, ct);
        var position = await ((IReactionCheckpointSourceStore)checkpoints).ReadCheckpointSourceAsync(Identity, saved, ct);
        _outcome = static _ => Result.Success;
        var completed = await runner.RunAsync(reactor, saved, 512, ct);

        // Assert
        Assert.Equal(saved, Assert.IsType<ProcessorFailureException>(error).Checkpoint);
        Assert.Equal(await _events.CursorAfterAsync(Source, 2), saved.Cursor);
        Assert.True(await position!.MatchesAsync(_events, ct));
        Assert.Equal(await _events.CursorAfterAsync(Source, 5), completed.Cursor);
        Assert.Equal([1, 2, 3, 3, 4, 5], _handled);
        Assert.Equal(2, source.EventPages);
    }

    /// <summary>When progress cannot be saved, the handler's failure is still the one reported.</summary>
    [Fact]
    public async Task ShouldReportHandlerFailureGivenPartialSaveFails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(3);
        _outcome = static value => value == 3 ? Result.Failure(RequestError.Unavailable("offline")) : Result.Success;
        _checkpoints.SaveFailure = new IOException("store offline");
        var reactor = TestProcessors.Reactor(new SingleHandler(this), _checkpoints, Source, Identity.ComponentName);

        // Act
        var error = await Record.ExceptionAsync(() => new ReactorRunner(_events)
            .RunAsync(reactor, ProjectionCheckpoint.Start, 512, ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
        Assert.Equal(RequestErrorKind.Unavailable, failure.Error!.Kind);
        Assert.Equal(ProjectionCheckpoint.Start, failure.Checkpoint);
        Assert.Same(_checkpoints.SaveFailure, failure.CleanupException);
    }

    /// <summary>A worker told to stop inside a batch keeps what it handled, wherever the stop lands.</summary>
    [Theory]
    [InlineData("after event 2", 2, new[] { 1, 2, 3, 4, 5 })]
    [InlineData("during event 3", 2, new[] { 1, 2, 3, 3, 4, 5 })]
    [InlineData("while saving", 5, new[] { 1, 2, 3, 4, 5 })]
    public async Task ShouldKeepHandledEventsGivenStopInsideBatch(string moment, int kept, int[] expected)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(5);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _outcome = value =>
        {
            if (moment == "after event 2" && value == 2 || moment == "during event 3" && value == 3)
                stop.Cancel();

            if (moment == "during event 3")
                stop.Token.ThrowIfCancellationRequested();

            return Result.Success;
        };

        if (moment == "while saving")
            _checkpoints.Saving = _ => stop.CancelAsync();

        var reactor = TestProcessors.Reactor(new SingleHandler(this), _checkpoints, Source, Identity.ComponentName);
        var runner = new ReactorRunner(_events);

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start, 512, stop.Token).AsTask());
        var saved = await _checkpoints.LoadAsync(Identity, ct);
        _outcome = static _ => Result.Success;
        _checkpoints.Saving = null;
        var completed = await runner.RunAsync(reactor, saved, 512, ct);

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(await _events.CursorAfterAsync(Source, kept), saved.Cursor);
        Assert.Equal(await _events.CursorAfterAsync(Source, 5), completed.Cursor);
        Assert.Equal(expected, _handled);
    }

    /// <summary>A stop during a batch handler saves nothing, because the handler answers for all of its events.</summary>
    [Fact]
    public async Task ShouldReplayWholeBatchGivenStopInsideBatchHandler()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(3);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _outcome = value =>
        {
            if (value == 2)
                stop.Cancel();

            stop.Token.ThrowIfCancellationRequested();
            return Result.Success;
        };
        var reactor = TestProcessors.Reactor(new BatchHandler(this), _checkpoints, Source, Identity.ComponentName);

        // Act
        var error = await Record.ExceptionAsync(() => new ReactorRunner(_events)
            .RunAsync(reactor, ProjectionCheckpoint.Start, 512, stop.Token).AsTask());

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(ProjectionCheckpoint.Start, await _checkpoints.LoadAsync(Identity, ct));
    }

    /// <summary>A worker whose replacement has already moved on still stops normally, and leaves that progress alone.</summary>
    [Fact]
    public async Task ShouldStopNormallyGivenReplacementAlreadySavedProgress()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(5);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var replacement = new ProjectionCheckpoint(await _events.CursorAfterAsync(Source, 4));
        _outcome = value =>
        {
            if (value == 2)
                stop.Cancel();

            return Result.Success;
        };
        _checkpoints.Saving = async _ => await _checkpoints.SaveAsync(Identity, replacement, ct);
        var reactor = TestProcessors.Reactor(new SingleHandler(this), _checkpoints, Source, Identity.ComponentName);

        // Act
        var error = await Record.ExceptionAsync(() => new ReactorRunner(_events)
            .RunAsync(reactor, ProjectionCheckpoint.Start, 512, stop.Token).AsTask());

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        _ = Assert.IsType<ProjectionConcurrencyException>(error!.Data["Portia.CleanupException"]);
        Assert.Equal(replacement, await _checkpoints.LoadAsync(Identity, ct));
    }

    /// <summary>
    ///     A worker that lost its ownership saves nothing. Its successor may have read the checkpoint already,
    ///     and would have to repeat its batch if that changed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldLeaveProgressToSuccessorGivenOwnershipLost(bool whileSaving)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(5);
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lost.Token);
        _outcome = value =>
        {
            if (value == 2)
                (whileSaving ? stop : lost).Cancel();

            return Result.Success;
        };

        if (whileSaving)
            _checkpoints.Saving = _ => lost.CancelAsync();

        var reactor = TestProcessors.Reactor(new SingleHandler(this), _checkpoints, Source, Identity.ComponentName);

        // Act
        var error = await Record.ExceptionAsync(() => new ReactorRunner(_events).RunPassAsync(reactor,
            ProjectionCheckpoint.Start, ProjectionRunOptions.Default with { OwnershipLost = lost.Token }, stop.Token).AsTask());

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal([1, 2], _handled);
        Assert.Equal(ProjectionCheckpoint.Start, await _checkpoints.LoadAsync(Identity, ct));
    }

    /// <summary>A checkpoint store that does not answer cannot hold up a stop.</summary>
    [Fact]
    public async Task ShouldBoundSaveGivenStopAndUnresponsiveStore()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AppendAsync(3);
        var clock = new ManualTestClock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _outcome = value =>
        {
            if (value == 2)
                stop.Cancel();

            return Result.Success;
        };
        _checkpoints.Saving = static token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        var reactor = TestProcessors.Reactor(new SingleHandler(this), _checkpoints, Source, Identity.ComponentName);

        // Act
        var run = new ReactorRunner(_events, timeProvider: clock)
            .RunAsync(reactor, ProjectionCheckpoint.Start, 512, stop.Token).AsTask();
        var limit = await clock.WaitForDelayAsync(ct);
        clock.Advance(limit);
        var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.InRange(limit, TimeSpan.FromMilliseconds(1), new MultiTenantRunnerOptions().ShutdownGrace / 2);
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(ProjectionCheckpoint.Start, await _checkpoints.LoadAsync(Identity, ct));
    }

    async Task AppendAsync(int count)
    {
        var id = Uuid.CreateVersion4();
        await _events.AppendAsync(new EventStreamAddress("test", "reactors", id.ToString()), 0,
            [.. Enumerable.Range(1, count).Select(value => DomainEventSeed.Attach(new ValueChanged(value), id, (ulong)value))],
            TestContext.Current.CancellationToken);
    }

    Result Handle(int value)
    {
        _handled.Add(value);
        return _outcome(value);
    }

    internal sealed class SingleHandler(ReactorPartialProgressTests test) : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(test.Handle(context.Trigger.Value));
    }

    internal sealed class BatchHandler(ReactorPartialProgressTests test) : IBatchReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<ValueChanged>> contexts, CancellationToken ct)
        {
            test._batchSizes.Add(contexts.Count);
            var results = contexts.Select(context => test.Handle(context.Trigger.Value)).ToArray();
            return ValueTask.FromResult(results.FirstOrDefault(static result => !result.IsSuccess, Result.Success));
        }
    }

    // Serves pages of only the handled events, as a broker with server-side filtering does.
    sealed class PagedSource(InMemoryEventStore events) : IDomainEventReader, IFilteredProcessorSource
    {
        internal int EventPages { get; private set; }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct = default) =>
            events.ReadAsync(stream, fromOffset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct = default) =>
            events.ReadAsync(pattern, cursor, ct);

        public ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct = default) =>
            events.ReadRecordAsync(stream, offset, ct);

        public async ValueTask<FilteredProcessorPage?> ReadProcessorPageAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            IReadOnlyList<Type> eventTypes,
            int limit,
            CancellationToken ct
        )
        {
            var records = new List<DomainEventRecord>();

            await foreach (var record in events.ReadAsync(pattern, cursor, ct))
                records.Add(record);

            if (records.Count == 0)
                return new FilteredProcessorPage([], cursor, null, 0, true);

            EventPages++;
            var matches = new List<DomainEventRecord>();
            var starts = new List<int>();
            var gap = false;

            foreach (var record in records)
            {
                if (!eventTypes.Contains(record.Event.GetType()))
                {
                    gap = true;
                    continue;
                }

                if (gap && matches.Count > 0)
                    starts.Add(matches.Count);

                gap = false;
                matches.Add(record);
            }

            return new FilteredProcessorPage(matches, records[^1].NextCursor, new ProcessorSource(records[^1]),
                records.Count, true, starts.Count == 0 ? null : starts);
        }
    }

    sealed class SwitchableCheckpointStore : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        readonly InMemoryProjectionCheckpointStore _inner = new();

        internal Exception? SaveFailure { get; set; }

        // Runs before each conditional save reaches the store, with the token that save was given.
        internal Func<CancellationToken, Task>? Saving { get; set; }

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            _inner.LoadAsync(identity, ct);

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
            _inner.SaveAsync(identity, checkpoint, ct);

        public async ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        )
        {
            if (SaveFailure is { } failure)
                throw failure;

            if (Saving is { } saving)
                await saving(ct);

            ct.ThrowIfCancellationRequested();
            await ((IConditionalProjectionCheckpointStore)_inner).SaveAsync(identity, expected, checkpoint, ct);
        }
    }
}
