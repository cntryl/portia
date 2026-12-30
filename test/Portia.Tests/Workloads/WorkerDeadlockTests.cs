namespace Cntryl.Portia;

/// <summary>
///     Work that waits for other work on the same worker must not keep that work from running. Whatever holds
///     the last capacity gives it back in the end, and keeps running without it.
/// </summary>
public sealed class WorkerDeadlockTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(300);

    /// <summary>A handler waits for a processor that needs the slots and dependencies the waiting handlers hold.</summary>
    /// <param name="slots">The number of worker slots, all held by waiting handlers.</param>
    /// <param name="kind">The kind of processor that waits.</param>
    [Theory]
    [InlineData(1, "reactor")]
    [InlineData(1, "projector")]
    [InlineData(4, "reactor")]
    [InlineData(8, "projector")]
    public async Task ShouldRunAwaitedProcessorGivenEverySlotWaitsForIt(int slots, string kind)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var gate = new WorkerAdmission(slots, TimeProvider.System) { StallThreshold = Threshold };
        var ready = Signal();
        var waiting = 0;
        var completed = 0;
        var attempts = 0;
        var waits = new WorkloadLifecycleDescriptor(async token =>
        {
            _ = Interlocked.Increment(ref attempts);
            _ = Interlocked.Increment(ref waiting);
            await ready.Task.WaitAsync(token);
            _ = Interlocked.Increment(ref completed);
            return default;
        }, kind: kind);
        var awaited = new WorkloadLifecycleDescriptor(token =>
        {
            // It is ready only once every handler already waits for it, which is the worst order.
            if (Volatile.Read(ref waiting) == slots)
                _ = ready.TrySetResult();

            return ValueTask.FromResult(default(ProjectionPassResult));
        });
        WorkloadRegistration[] processors = [
            .. Enumerable.Range(0, slots).Select(index => Register($"waits-{index}", waits)),
            Register("awaited", awaited)];
        using var worker = new PortiaWorkloadService(services.GetRequiredService<IServiceScopeFactory>(), processors,
            services.GetRequiredService<IServiceProviderIsService>(), [], workerAdmission: gate,
            partitionCoordinators: [new LocalShard()]);

        // Act
        await worker.StartAsync(ct);
        var stuck = await Record.ExceptionAsync(() => ready.Task.WaitAsync(Bound, ct));
        var finished = await Record.ExceptionAsync(() => WaitUntilAsync(() => Volatile.Read(ref completed) >= slots, ct));
        await worker.StopAsync(ct);

        // Assert
        Assert.Null(stuck);
        Assert.Null(finished);
        Assert.True(attempts >= slots);
        Assert.Equal(0, gate.ObserveWorker().InFlight);
    }

    /// <summary>
    ///     Stalled and waiting steps can depend on the projector whose schema is prepared next, so only other
    ///     preparations may put it off.
    /// </summary>
    /// <param name="stalled">Whether the other steps stalled while running, or still wait for admission.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldAllowPreparationGivenManyStepsAwayForOtherReasons(bool stalled)
    {
        // Arrange
        const int others = 100;
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(others + 1, new ManualTestClock());
        var admitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = new List<Task>();

        for (var index = 0; index < others; index++)
        {
            var other = await BeginAsync(gate, ct);

            if (stalled)
                other.Leave();
            else
                waits.Add(other.WaitAsync(admitted.Task));
        }

        var projector = await BeginAsync(gate, ct);

        // Act
        var prepares = projector.TryPrepare();
        admitted.SetResult(true);
        await Task.WhenAll(waits);

        // Assert
        Assert.True(prepares);
    }

    /// <summary>A step that waited before it ran is stalled like any other. It must not use up room to wait.</summary>
    [Fact]
    public async Task ShouldLetStepsWaitWithoutSlotGivenManyStalledAfterWaiting()
    {
        // Arrange
        const int others = 128;
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(1, new ManualTestClock());

        for (var index = 0; index < others; index++)
        {
            var other = await BeginAsync(gate, ct);
            var admitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var wait = other.WaitAsync(admitted.Task);
            admitted.SetResult(true);
            _ = await wait;
            other.Leave();
        }

        var step = await BeginAsync(gate, ct);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var waiting = step.WaitAsync(pending.Task);
        var next = gate.Turns.EnterAsync(false, ct);
        var started = next.IsCompleted;
        pending.SetResult(true);
        _ = await waiting;

        // Assert
        Assert.True(started);
    }

    /// <summary>Capacity can be taken back before the pass has attached what it does about it.</summary>
    [Fact]
    public async Task ShouldReturnDispatchSlotGivenPermitStalledBeforePassObservedIt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(1, clock);
        var turn = new DispatchTurn(gate, []);
        await gate.Turns.EnterAsync(false, ct);
        turn.Begin(gate.Turns, static () => { });
        using var permit = await gate.EnterAsync([], false, ct);
        clock.Advance(gate.StallThreshold);
        gate.ReleaseStalled();

        // Act
        permit.OnStalled(turn.Leave);
        var next = gate.Turns.EnterAsync(false, ct);
        var admitted = next.IsCompleted;
        turn.End();

        // Assert
        Assert.True(admitted);
    }

    /// <summary>A stall notification can arrive after the next pass has already taken its turn.</summary>
    [Fact]
    public async Task ShouldKeepSuccessorTurnGivenALateStallCallback()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var provider = WorkloadLifecycleTestHost.Create();
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(1, clock);
        var registration = Register("two-turns", new WorkloadLifecycleDescriptor(static _ => ValueTask.FromResult(default(ProjectionPassResult))));
        var identity = new WorkloadIdentity(registration.Name);
        var status = new ProcessorRuntimeStatusRegistry().Start(identity, 1, clock, ct);
        var turn = await BeginAsync(gate, ct);
        var pass = new WorkloadPass(provider.GetRequiredService<IServiceScopeFactory>(), gate,
            registration, identity, null, status, null, turn);
        using var first = await gate.EnterAsync([], false, ct);
        var stalled = pass.TrackPermit(first);
        Action? delayed = null;
        first.OnStalled(() => delayed = stalled);
        clock.Advance(gate.StallThreshold);
        gate.ReleaseStalled();
        turn.End();
        await gate.Turns.EnterAsync(false, ct);
        turn.Begin(gate.Turns, static () => { });
        using var successor = await gate.EnterAsync([], false, ct);
        var successorStalled = pass.TrackPermit(successor);

        // Act
        delayed!();
        var held = status.Observe()!.HoldsPermit;
        var next = gate.Turns.EnterAsync(false, stopping.Token);
        var enteredEarly = next.IsCompleted;
        successorStalled();
        await next.WaitAsync(Bound, ct);
        turn.End();
        gate.Turns.Exit();

        // Assert
        Assert.True(held);
        Assert.False(enteredEarly);
        Assert.False(status.Observe()!.HoldsPermit);
    }

    /// <summary>A scheduled request can wait for a processor too.</summary>
    [Fact]
    public async Task ShouldAdmitProcessorGivenScheduledRequestHoldsTheLastSlot()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(1, clock);
        using var schedule = await ((IScheduledRequestAdmission)gate).EnterScheduleAsync(ct);
        var processor = gate.EnterAsync([WorkerAdmission.Operations], false, ct);

        // Act
        clock.Advance(gate.StallThreshold - TimeSpan.FromSeconds(1));
        gate.ReleaseStalled();
        var early = processor.IsCompleted;
        clock.Advance(TimeSpan.FromSeconds(1));
        gate.ReleaseStalled();
        var admitted = await Record.ExceptionAsync(() => processor.WaitAsync(TimeSpan.FromSeconds(2), ct));
        schedule!.Dispose();
        var inFlight = gate.ObserveWorker().InFlight;

        // Assert
        Assert.False(early);
        Assert.Null(admitted);
        Assert.Equal(1, inFlight);
    }

    /// <summary>Work queued for another dependency does not use the slot and operations capacity that are free.</summary>
    [Fact]
    public async Task ShouldAdmitScheduleGivenQueuedWorkNeedsAnotherDependency()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(4, new ManualTestClock(), Pool(1));
        using var projector = await gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        var queued = gate.EnterAsync([WorkerAdmission.Projections], false, ct);

        // Act
        using var schedule = await ((IScheduledRequestAdmission)gate).EnterScheduleAsync(ct);
        var stillQueued = !queued.IsCompleted;
        projector.Dispose();
        (await queued).Dispose();

        // Assert
        Assert.NotNull(schedule);
        Assert.True(stillQueued);
    }

    /// <summary>A worker that is always full must not skip the same schedule every time.</summary>
    [Fact]
    public async Task ShouldRunScheduleInTurnGivenWorkerIsFull()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(1, new ManualTestClock());
        var running = await gate.EnterAsync([], false, ct);

        // Act
        var firing = ((IScheduledRequestAdmission)gate).EnterScheduleAsync(ct).AsTask();
        var waited = !firing.IsCompleted;
        running.Dispose();
        using var schedule = await firing.WaitAsync(Bound, ct);

        // Assert
        Assert.True(waited);
        Assert.NotNull(schedule);
    }

    /// <summary>A firing does not wait forever, so later firings of its route are not lost behind it.</summary>
    [Fact]
    public async Task ShouldSkipScheduleGivenNoCapacityWithinThreshold()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(1, clock);
        using var running = await gate.EnterAsync([], false, ct);

        // Act
        var firing = ((IScheduledRequestAdmission)gate).EnterScheduleAsync(ct).AsTask();
        var waited = !firing.IsCompleted;
        clock.Advance(gate.StallThreshold + TimeSpan.FromSeconds(3));
        var schedule = await firing.WaitAsync(Bound, ct);

        // Assert
        Assert.True(waited);
        Assert.Null(schedule);
        Assert.Equal(0, gate.ObserveWorker().Queued);
    }

    /// <summary>
    ///     A projector keeps its connection while its handler runs. If it waits for a projector that needs the
    ///     last one, it has to be rolled back, or neither ever finishes.
    /// </summary>
    [Fact]
    public async Task ShouldRunAwaitedProjectorGivenWaitingProjectorHoldsTheLastConnection()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var gate = new WorkerAdmission(4, TimeProvider.System, Pool(1)) { StallThreshold = Threshold };
        using var connections = new SemaphoreSlim(1);
        var holding = Signal();
        var ready = Signal();
        var finished = Signal();
        var waits = new WorkloadLifecycleDescriptor(async token =>
        {
            using var connection = Connect(connections);
            _ = holding.TrySetResult();
            await ready.Task.WaitAsync(token);
            _ = finished.TrySetResult();
            return default;
        });
        var awaited = new WorkloadLifecycleDescriptor(async token =>
        {
            await holding.Task.WaitAsync(token);
            using var connection = Connect(connections);
            _ = ready.TrySetResult();
            return default;
        });
        using var worker = Worker(services, gate, [Register("waits", waits), Register("awaited", awaited)]);

        // Act
        await worker.StartAsync(ct);
        var stuck = await Record.ExceptionAsync(() => finished.Task.WaitAsync(Bound, ct));
        await worker.StopAsync(ct);

        // Assert
        Assert.Null(stuck);
        Assert.Equal(0, gate.ObserveWorker().InFlight);
    }

    /// <summary>A batch that is only slow must finish in the end, however often others need its connection.</summary>
    [Fact]
    public async Task ShouldFinishSlowProjectorGivenOthersNeedItsConnection()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var gate = new WorkerAdmission(4, TimeProvider.System, Pool(1)) { StallThreshold = Threshold };
        var finished = Signal();
        var others = 0;
        var attempts = 0;
        var slow = new WorkloadLifecycleDescriptor(async token =>
        {
            _ = Interlocked.Increment(ref attempts);
            await Task.Delay(TimeSpan.FromMilliseconds(1500), token);
            _ = finished.TrySetResult();
            return default;
        });
        var other = new WorkloadLifecycleDescriptor(token =>
        {
            _ = Interlocked.Increment(ref others);
            return ValueTask.FromResult(default(ProjectionPassResult));
        });
        using var worker = Worker(services, gate, [
            new WorkloadRegistration(slow, "slow", WorkloadScope.Global, static options => options.FailureAttemptLimit = 1),
            Register("other", other)]);

        // Act
        await worker.StartAsync(ct);
        var stuck = await Record.ExceptionAsync(() => finished.Task.WaitAsync(TimeSpan.FromSeconds(30), ct));
        await worker.StopAsync(ct);

        // Assert
        Assert.Null(stuck);
        Assert.InRange(attempts, 2, 6);
        Assert.True(others > 0);
    }

    /// <summary>A reactor can have had effects already, so it is never ended to make room for other work.</summary>
    [Fact]
    public async Task ShouldNotRepeatReactorGivenOthersNeedItsDependency()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var gate = new WorkerAdmission(4, TimeProvider.System,
            dependencyCapacities: [new WorkerDependencyCapacity("catalog.pool", 1)])
        {
            StallThreshold = Threshold
        };
        var ready = Signal();
        var finished = Signal();
        var started = 0;
        var cancelled = 0;
        var waits = new WorkloadLifecycleDescriptor(async token =>
        {
            if (Interlocked.Increment(ref started) > 1)
                return default;

            await using var registration = token.Register(() => Interlocked.Increment(ref cancelled));
            await ready.Task.WaitAsync(token);
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            _ = finished.TrySetResult();
            return default;
        }, kind: "reactor");
        var awaited = new WorkloadLifecycleDescriptor(token =>
        {
            if (Volatile.Read(ref started) != 0)
                _ = ready.TrySetResult();

            return ValueTask.FromResult(default(ProjectionPassResult));
        }, kind: "reactor");
        using var worker = Worker(services, gate, [Shared("waits", waits), Shared("awaited", awaited)]);

        // Act
        await worker.StartAsync(ct);
        var stuck = await Record.ExceptionAsync(() => finished.Task.WaitAsync(Bound, ct));
        var ended = Volatile.Read(ref cancelled);
        await worker.StopAsync(ct);

        // Assert
        Assert.Null(stuck);
        Assert.Equal(0, ended);

        static WorkloadRegistration Shared(string name, WorkloadLifecycleDescriptor descriptor) =>
            new(descriptor, name, WorkloadScope.Global, static options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(20);
                options.Dependencies.Add("catalog.pool");
            });
    }

    /// <summary>A connection stays counted until the stalled work that holds it ends, and is free again after that.</summary>
    [Fact]
    public async Task ShouldFreeConnectionGivenStalledWorkEnds()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock, Pool(1));
        var stalled = await gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        stalled.OnAbandoned(static () => { }, TimeSpan.MaxValue);
        clock.Advance(gate.StallThreshold);
        gate.ReleaseStalled();

        // Act
        var next = gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        var waited = !next.IsCompleted;
        stalled.Dispose();
        using var permit = await next.WaitAsync(Bound, ct);

        // Assert
        Assert.True(waited);
        Assert.Equal(1, gate.ObserveWorker().InFlight);
    }

    /// <summary>However many steps wait for a saturated dependency, they leave the dispatch slots to other work.</summary>
    [Fact]
    public async Task ShouldKeepDispatchSlotFreeGivenManyStepsWait()
    {
        // Arrange
        const int others = 300;
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(1, new ManualTestClock());
        var admitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = new List<Task>();
        var refused = 0;

        // Act
        for (var index = 0; index < others; index++)
        {
            var turn = gate.Turns.EnterAsync(false, ct);

            if (!turn.IsCompleted)
            {
                refused++;
                break;
            }

            var step = new DispatchTurn(gate, []);
            step.Begin(gate.Turns, static () => { });
            waits.Add(step.WaitAsync(admitted.Task));
        }

        admitted.SetResult(true);
        await Task.WhenAll(waits);

        // Assert
        Assert.Equal(0, refused);
    }

    /// <summary>A full queue for one dependency does not refuse work that can start at once.</summary>
    [Fact]
    public async Task ShouldAdmitWorkGivenQueueIsFullOfWorkForAnotherDependency()
    {
        // Arrange
        const int queueLimit = 256;
        var ct = TestContext.Current.CancellationToken;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var gate = new WorkerAdmission(4, new ManualTestClock(), Pool(1));
        using var projector = await gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        var queued = Enumerable.Range(0, queueLimit)
            .Select(_ => gate.TryEnterAsync([WorkerAdmission.Projections], false, stopping.Token)).ToArray();

        // Act
        using var reactor = await gate.TryEnterAsync([WorkerAdmission.Operations], false, ct);
        var refused = await gate.TryEnterAsync([WorkerAdmission.Projections], false, ct);
        await stopping.CancelAsync();
        _ = await Record.ExceptionAsync(() => Task.WhenAll(queued));

        // Assert
        Assert.NotNull(reactor);
        Assert.Null(refused);
    }

    /// <summary>
    ///     A slow batch is rolled back only when nobody else gets a connection. While others still finish and hand
    ///     theirs on, its work would be thrown away for nothing.
    /// </summary>
    [Fact]
    public async Task ShouldKeepSlowBatchGivenConnectionsStillTurnOver()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock, Pool(2));
        var abandoned = 0;
        using var slow = await gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        slow.OnAbandoned(() => abandoned++, gate.StallThreshold);
        clock.Advance(gate.StallThreshold);
        gate.ReleaseStalled();
        var quick = await gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        quick.OnAbandoned(static () => { }, TimeSpan.MaxValue);
        var next = gate.EnterAsync([WorkerAdmission.Projections], false, ct);

        // Act
        clock.Advance(TimeSpan.FromSeconds(1));
        gate.ReleaseStalled();
        var whileTurningOver = abandoned;
        quick.Dispose();
        using var held = await next;
        held.OnAbandoned(static () => { }, TimeSpan.MaxValue);
        var starved = gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        clock.Advance(gate.StallThreshold - TimeSpan.FromSeconds(1));
        gate.ReleaseStalled();
        var beforeThreshold = abandoned;
        clock.Advance(TimeSpan.FromSeconds(1));
        gate.ReleaseStalled();
        held.Dispose();
        slow.Dispose();
        (await starved).Dispose();

        // Assert
        Assert.Equal(0, whileTurningOver);
        Assert.Equal(0, beforeThreshold);
        Assert.Equal(1, abandoned);
    }

    /// <summary>A rollback takes time. Until it had its chance to help, no other batch is rolled back too.</summary>
    [Fact]
    public async Task ShouldRollBackOneBatchAtATimeGivenRollbackTakesLong()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock, Pool(2));
        var abandoned = 0;
        using var first = await gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        using var second = await gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        first.OnAbandoned(() => abandoned++, gate.StallThreshold);
        second.OnAbandoned(() => abandoned++, gate.StallThreshold);
        var waiting = gate.EnterAsync([WorkerAdmission.Projections], false, ct);

        // Act
        clock.Advance(gate.StallThreshold);
        gate.ReleaseStalled();
        clock.Advance(TimeSpan.FromSeconds(3));
        gate.ReleaseStalled();
        var whileRollingBack = abandoned;
        clock.Advance(gate.StallThreshold);
        gate.ReleaseStalled();
        var whenItDidNotHelp = abandoned;
        first.Dispose();
        (await waiting).Dispose();

        // Assert
        Assert.Equal(1, whileRollingBack);
        Assert.Equal(2, whenItDidNotHelp);
    }

    /// <summary>
    ///     Capacity is taken back from stalled work once a second. A firing that came just after that work must not
    ///     give up right before its turn.
    /// </summary>
    [Fact]
    public async Task ShouldRunScheduleGivenStalledWorkIsReleasedAtTheNextSweep()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(1, clock);
        using var running = await gate.EnterAsync([], false, ct);
        var firing = ((IScheduledRequestAdmission)gate).EnterScheduleAsync(ct).AsTask();

        // Act
        clock.Advance(gate.StallThreshold + TimeSpan.FromSeconds(1));
        gate.ReleaseStalled();
        using var schedule = await firing.WaitAsync(Bound, ct);

        // Assert
        Assert.NotNull(schedule);
    }

    /// <summary>A schedule can retry entry without expanding the worker admission queue.</summary>
    [Fact]
    public async Task ShouldKeepWaitingGivenAFullScheduleAdmissionQueue()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock, dependencyCapacities: [
            new WorkerDependencyCapacity("blocked", 1), new WorkerDependencyCapacity(WorkerAdmission.Operations, 1)]);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var blocked = await gate.EnterAsync(["blocked"], false, ct);
        using var operations = await gate.EnterAsync([WorkerAdmission.Operations], false, ct);
        var waiters = Enumerable.Range(0, 256)
            .Select(_ => gate.TryEnterAsync(["blocked"], false, stopping.Token)).ToArray();

        // Act
        var firing = ((IScheduledRequestAdmission)gate).EnterScheduleAsync(ct).AsTask();
        var waited = !firing.IsCompleted;
        operations.Dispose();
        clock.Advance(TimeSpan.FromMilliseconds(10));
        using var admitted = await firing.WaitAsync(Bound, ct);
        var queued = gate.ObserveWorker().Queued;
        await stopping.CancelAsync();
        _ = await Record.ExceptionAsync(() => Task.WhenAll(waiters));

        // Assert
        Assert.True(waited);
        Assert.NotNull(admitted);
        Assert.Equal(256, queued);
        Assert.Equal(0, gate.ObserveWorker().Queued);
    }

    /// <summary>The schedule's deadline includes the entire threshold and its grace period.</summary>
    /// <param name="release">Whether capacity is released during the grace period.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldHonorTwoDayScheduleDeadlineGivenNoEarlyCapacity(bool release)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(1, clock) { StallThreshold = TimeSpan.FromDays(2) };
        using var busy = await gate.EnterAsync([], false, ct);

        // Act
        var firing = ((IScheduledRequestAdmission)gate).EnterScheduleAsync(ct).AsTask();
        clock.Advance(TimeSpan.FromDays(1));
        var afterFirstDay = gate.ObserveWorker().Queued;
        clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
        var duringGrace = gate.ObserveWorker().Queued;

        if (release)
            gate.ReleaseStalled();
        else
            clock.Advance(TimeSpan.FromSeconds(1));

        using var admitted = await firing.WaitAsync(Bound, ct);

        // Assert
        Assert.Equal(1, afterFirstDay);
        Assert.Equal(1, duringGrace);
        Assert.Equal(release, admitted is not null);
        Assert.Equal(0, gate.ObserveWorker().Queued);
    }

    /// <summary>A schedule that is stopping is cancelled. It was not skipped.</summary>
    [Fact]
    public async Task ShouldCancelScheduleGivenWorkerStopsWhileItWaits()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var gate = new WorkerAdmission(1, new ManualTestClock());
        using var running = await gate.EnterAsync([], false, ct);
        var firing = ((IScheduledRequestAdmission)gate).EnterScheduleAsync(stopping.Token).AsTask();

        // Act
        await stopping.CancelAsync();
        var failure = await Record.ExceptionAsync(() => firing.WaitAsync(Bound, ct));

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(0, gate.ObserveWorker().Queued);
    }

    /// <summary>Two handlers that wait for each other cannot finish in any order. They must not hold up anything else.</summary>
    [Fact]
    public async Task ShouldKeepRunningOtherWorkGivenHandlersWaitForEachOther()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var gate = new WorkerAdmission(1, TimeProvider.System) { StallThreshold = Threshold };
        var started = 0;
        var passes = 0;
        var cycle = new WorkloadLifecycleDescriptor(async token =>
        {
            _ = Interlocked.Increment(ref started);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return default;
        }, kind: "reactor");
        var other = new WorkloadLifecycleDescriptor(token =>
        {
            if (Volatile.Read(ref started) == 2)
                _ = Interlocked.Increment(ref passes);

            return ValueTask.FromResult(default(ProjectionPassResult));
        });
        using var worker = Worker(services, gate, [Register("first", cycle), Register("second", cycle), Register("other", other)]);

        // Act
        await worker.StartAsync(ct);
        var blocked = await Record.ExceptionAsync(() => WaitUntilAsync(() => Volatile.Read(ref passes) >= 5, ct));
        await worker.StopAsync(ct);

        // Assert
        Assert.Null(blocked);
        Assert.Equal(2, started);
    }

    /// <summary>Stall detection cannot override a measured emergency when the worker drains.</summary>
    [Fact]
    public async Task ShouldKeepEmergencyStoppedGivenAllPassesDrain()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        var emergency = new WorkerHostPressureSample(4, 1, 1024, false, false);
        var running = await gate.EnterAsync([], false, ct);
        gate.ObserveHostPressure(emergency);
        var first = gate.EnterAsync([], false, pending.Token);

        // Act
        clock.Advance(gate.StallThreshold);
        gate.ObserveHostPressure(emergency);
        var whileRunning = first.IsCompleted;
        running.Dispose();
        gate.ObserveHostPressure(emergency);
        var justDrained = first.IsCompleted;
        clock.Advance(gate.StallThreshold);
        gate.ObserveHostPressure(emergency);
        var admitted = first.IsCompleted;
        await pending.CancelAsync();
        var canceled = await Record.ExceptionAsync(() => first);

        // Assert
        Assert.False(whileRunning);
        Assert.False(justDrained);
        Assert.False(admitted);
        Assert.IsAssignableFrom<OperationCanceledException>(canceled);
        Assert.Equal("host_memory_emergency", gate.ObserveWorker().Reason);
    }

    static async Task<DispatchTurn> BeginAsync(WorkerAdmission gate, CancellationToken ct)
    {
        await gate.Turns.EnterAsync(false, ct);
        var turn = new DispatchTurn(gate, []);
        turn.Begin(gate.Turns, static () => { });
        return turn;
    }

    // As a database provider declares its connection pool.
    static CapacityClassifier[] Pool(int size) => [new(static (_, _) => null, size, Dependency: WorkerAdmission.Projections)];

    static Connection Connect(SemaphoreSlim connections) =>
        connections.Wait(0) ? new Connection(connections) : throw new InvalidOperationException("The pool is empty.");

    static PortiaWorkloadService Worker(ServiceProvider services, WorkerAdmission gate, WorkloadRegistration[] processors) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), processors,
            services.GetRequiredService<IServiceProviderIsService>(), [], workerAdmission: gate,
            partitionCoordinators: [new LocalShard()]);

    static WorkloadRegistration Register(string name, WorkloadLifecycleDescriptor descriptor) =>
        new(descriptor, name, WorkloadScope.Global, static options => options.PollInterval = TimeSpan.FromMilliseconds(20));

    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Bound);

        while (!condition())
            await Task.Delay(5, deadline.Token);
    }

    sealed class Connection(SemaphoreSlim connections) : IDisposable
    {
        public void Dispose() => connections.Release();
    }

    sealed class LocalShard : IWorkloadPartitionCoordinator
    {
        public TimeSpan ReconciliationInterval => TimeSpan.FromSeconds(1);

        public Task RunPartitionsAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<Func<WorkloadPartition>, WorkloadOwnership, Task> run,
            CancellationToken ct = default
        )
        {
            var keys = workloads().ToArray();
            var partition = new WorkloadPartition(keys, keys.Contains);
            return run(() => partition, new WorkloadOwnership(ct));
        }
    }
}
