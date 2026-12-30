namespace Cntryl.Portia;

/// <summary>One stuck part of a worker must not silently stop the parts that depend on nothing it holds.</summary>
public sealed class WorkerIsolationTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    /// <summary>A lease keeps renewing while a removed workload cleans up, so its shard must keep working too.</summary>
    /// <param name="running">Whether the removed workload was running a pass.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldKeepDispatchingGivenRemovedWorkloadCannotFinishCleanup(bool running)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var kept = new WorkloadIdentity("kept");
        var removed = new WorkloadIdentity("removed");
        var membership = new WorkloadPartition([removed, kept], _ => true);
        var passes = new SemaphoreSlim(0);
        var started = Signal();
        var cleaning = Signal();
        var release = Signal();
        var run = new ShardDispatch(new PassGate(2), clock, TimeSpan.FromSeconds(1)).RunAsync(
            () => Volatile.Read(ref membership), (key, wake, ownership) => new(async (woken, token) =>
            {
                if (key == kept)
                {
                    _ = passes.Release();
                    return new ShardDispatch.Schedule(TimeSpan.FromSeconds(1));
                }

                _ = started.TrySetResult();

                if (running)
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);

                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }, async saveTime =>
            {
                if (key == kept)
                    return;

                _ = cleaning.TrySetResult();
                await release.Task;
            }), owner.Token);
        await started.Task.WaitAsync(Bound, ct);
        await passes.WaitAsync(Bound, ct);

        // Act
        Volatile.Write(ref membership, new WorkloadPartition([kept], kept.Equals));
        await AdvanceUntilAsync(clock, () => cleaning.Task.IsCompleted, ct);

        while (passes.Wait(0, ct))
        {
            // Only passes that start after the cleanup is stuck count.
        }

        var continued = await Record.ExceptionAsync(() => AdvanceUntilAsync(clock, () => passes.CurrentCount >= 3, ct));
        release.SetResult();
        await owner.CancelAsync();
        await run.WaitAsync(Bound, ct);

        // Assert
        Assert.Null(continued);
    }

    /// <summary>
    ///     A workload assigned back waits for its own cleanup only. The cleanup of another one before it can hang,
    ///     and it must not keep this one from ending or from running again.
    /// </summary>
    [Fact]
    public async Task ShouldRestartWorkloadGivenAnotherCleanupHangs()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var stuck = new WorkloadIdentity("stuck");
        var returns = new WorkloadIdentity("returns");
        var membership = new WorkloadPartition([stuck, returns], _ => true);
        var release = Signal();
        var cleaning = 0;
        var ended = 0;
        var created = 0;
        var run = new ShardDispatch(new PassGate(2), clock, TimeSpan.FromSeconds(1)).RunAsync(
            () => Volatile.Read(ref membership), (key, wake, ownership) =>
            {
                if (key == returns)
                    _ = Interlocked.Increment(ref created);

                return new((woken, token) => ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan)),
                    async saveTime =>
                    {
                        if (key == returns)
                        {
                            _ = Interlocked.Increment(ref ended);
                            return;
                        }

                        _ = Interlocked.Increment(ref cleaning);
                        await release.Task;
                    });
            }, owner.Token);
        await WaitUntilAsync(() => Volatile.Read(ref created) == 1, ct);
        Volatile.Write(ref membership, new WorkloadPartition([returns], returns.Equals));
        await AdvanceUntilAsync(clock, () => Volatile.Read(ref cleaning) == 1, ct);

        // Act
        Volatile.Write(ref membership, new WorkloadPartition([], static _ => false));
        var ends = await Record.ExceptionAsync(() => AdvanceUntilAsync(clock, () => Volatile.Read(ref ended) == 1, ct));
        Volatile.Write(ref membership, new WorkloadPartition([returns], returns.Equals));
        var restarts = await Record.ExceptionAsync(() => AdvanceUntilAsync(clock, () => Volatile.Read(ref created) == 2, ct));
        release.SetResult();
        await owner.CancelAsync();
        await run.WaitAsync(Bound, ct);

        // Assert
        Assert.Null(ends);
        Assert.Null(restarts);
    }

    /// <summary>
    ///     A cleanup that is cancelled for its own reasons failed. The shard reports it and starts over, instead of
    ///     going on without ever ending another workload.
    /// </summary>
    [Fact]
    public async Task ShouldFailShardGivenCleanupIsCancelledByItself()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var removed = new WorkloadIdentity("removed");
        var membership = new WorkloadPartition([removed], removed.Equals);
        var started = Signal();
        var timeout = new TaskCanceledException("The store timed out.");
        var run = new ShardDispatch(new PassGate(2), clock, TimeSpan.FromSeconds(1)).RunAsync(
            () => Volatile.Read(ref membership), (key, wake, ownership) => new((woken, token) =>
            {
                _ = started.TrySetResult();
                return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan));
            }, saveTime => ValueTask.FromException(timeout)), owner.Token);
        await started.Task.WaitAsync(Bound, ct);

        // Act
        Volatile.Write(ref membership, new WorkloadPartition([], static _ => false));
        var ends = await Record.ExceptionAsync(() => AdvanceUntilAsync(clock, () => run.IsCompleted, ct));
        await owner.CancelAsync();
        var failure = await Record.ExceptionAsync(() => run.WaitAsync(Bound, ct));

        // Assert
        Assert.Null(ends);
        Assert.Same(timeout, failure);
    }

    /// <summary>The stop does not cancel cleanup, so a cleanup that was cancelled meanwhile failed by itself.</summary>
    [Fact]
    public async Task ShouldReportCancelledCleanupGivenShardStopsMeanwhile()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var removed = new WorkloadIdentity("removed");
        var membership = new WorkloadPartition([removed], removed.Equals);
        var started = Signal();
        var cleaning = Signal();
        var release = Signal();
        var timeout = new TaskCanceledException("The store timed out.");
        var run = new ShardDispatch(new PassGate(2), clock, TimeSpan.FromSeconds(1)).RunAsync(
            () => Volatile.Read(ref membership), (key, wake, ownership) => new((woken, token) =>
            {
                _ = started.TrySetResult();
                return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan));
            }, async saveTime =>
            {
                _ = cleaning.TrySetResult();
                await release.Task;
                throw timeout;
            }), owner.Token);
        await started.Task.WaitAsync(Bound, ct);
        Volatile.Write(ref membership, new WorkloadPartition([], static _ => false));
        await AdvanceUntilAsync(clock, () => cleaning.Task.IsCompleted, ct);

        // Act
        await owner.CancelAsync();
        release.SetResult();
        var failure = await Record.ExceptionAsync(() => run.WaitAsync(Bound, ct));

        // Assert
        Assert.Same(timeout, failure);
    }

    /// <summary>
    ///     A bootstrap assigned back is outstanding as soon as its earlier assignment has ended, even if the worker
    ///     is too busy to start it. Otherwise the worker reports ready without it.
    /// </summary>
    [Fact]
    public async Task ShouldAnnounceBootstrapGivenItReturnsWhileWorkerIsFull()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var busy = new WorkloadIdentity("busy");
        var other = new WorkloadIdentity("other");
        var bootstrap = new WorkloadIdentity("bootstrap");
        var membership = new WorkloadPartition([busy, bootstrap], _ => true);
        var release = Signal();
        var started = Signal();
        var cleaning = Signal();
        var created = 0;
        var others = 0;
        var otherAnnouncements = 0;
        var run = new ShardDispatch(new PassGate(1), clock, TimeSpan.FromSeconds(1)).RunAsync(
            () => Volatile.Read(ref membership), (key, wake, ownership) =>
            {
                if (key == bootstrap)
                    _ = Interlocked.Increment(ref created);
                else if (key == other)
                    _ = Interlocked.Increment(ref others);

                return new(async (woken, token) =>
                {
                    _ = started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return default;
                }, async saveTime =>
                {
                    if (key != bootstrap)
                        return;

                    _ = cleaning.TrySetResult();
                    await release.Task;
                });
            }, owner.Token, key =>
            {
                if (key == other)
                    _ = Interlocked.Increment(ref otherAnnouncements);

                return key == bootstrap;
            });
        await started.Task.WaitAsync(Bound, ct);
        Volatile.Write(ref membership, new WorkloadPartition([busy, other], key => key != bootstrap));
        await AdvanceUntilAsync(clock, () => cleaning.Task.IsCompleted && Volatile.Read(ref others) == 1, ct);

        // Act
        var beforeRejoin = Volatile.Read(ref otherAnnouncements);
        Volatile.Write(ref membership, new WorkloadPartition([busy, other, bootstrap], _ => true));
        await AdvanceUntilAsync(clock, () => Volatile.Read(ref otherAnnouncements) > beforeRejoin, ct);
        release.SetResult();
        var announced = await Record.ExceptionAsync(() => AdvanceUntilAsync(clock, () => Volatile.Read(ref created) == 2, ct));
        await owner.CancelAsync();
        await run.WaitAsync(Bound, ct);

        // Assert
        Assert.Null(announced);
        Assert.Equal(beforeRejoin + 1, otherAnnouncements);
    }

    /// <summary>Missing samples cannot establish that the emergency reserve is available again.</summary>
    [Fact]
    public async Task ShouldKeepEmergencyStopAndWarnGivenSamplerFails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        var sampler = new FailingSampler();
        var logger = new CapturingLogger();
        gate.ObserveHostPressure(new WorkerHostPressureSample(4, 1, 1024, false, false));
        var paused = gate.ObserveWorker().Target;
        var run = new HostPressureMonitor(gate, sampler, clock, logger).RunAsync(lifetime.Token);

        // Act
        await AdvanceUntilAsync(clock, () => sampler.Calls >= 5, ct);
        var briefly = gate.ObserveWorker().Target;
        await AdvanceUntilAsync(clock, () => sampler.Calls >= 60, ct);
        var missing = gate.ObserveWorker();
        gate.ObserveHostPressure(new WorkerHostPressureSample(4, 1, 1024, false, false));
        var measured = gate.ObserveWorker().Target;
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => run);

        // Assert
        Assert.Equal(0, paused);
        Assert.Equal(0, briefly);
        Assert.Equal(0, missing.Target);
        Assert.Equal("host_memory_emergency", missing.Reason);
        Assert.Equal(0, measured);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("trusted headroom reading", StringComparison.Ordinal));
        Assert.InRange(logger.Entries.Count, 2, 14);
    }

    /// <summary>A bootstrap that still waits for its first turn is outstanding work, so the worker is not ready.</summary>
    [Fact]
    public async Task ShouldCountBootstrapGivenItHasNotHadATurn()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var services = WorkloadLifecycleTestHost.Create();
        var registry = new ProcessorRuntimeStatusRegistry();
        var busy = Signal();
        var blocked = new WorkloadLifecycleDescriptor(async token =>
        {
            _ = busy.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return default;
        });
        WorkloadRegistration[] processors = [.. Enumerable.Range(0, 3)
            .Select(index => new WorkloadRegistration(blocked, $"processor-{index}", WorkloadScope.Global, null))];
        var bootstrap = new BootstrapRegistration("seed", WorkloadScope.Global, typeof(IBootstrapHandler), [],
            _ => throw new InvalidOperationException());
        using var worker = new PortiaWorkloadService(services.GetRequiredService<IServiceScopeFactory>(), processors,
            services.GetRequiredService<IServiceProviderIsService>(), [], bootstrapRegistrations: [bootstrap],
            processorRuntime: registry, workerAdmission: new WorkerAdmission(1, TimeProvider.System),
            partitionCoordinators: [new LocalShard()]);

        // Act
        await worker.StartAsync(ct);
        await busy.Task.WaitAsync(Bound, ct);
        await Task.Delay(200, ct);
        var outstanding = registry.ObserveBootstraps();
        await worker.StopAsync(ct);

        // Assert
        Assert.Equal("seed", Assert.Single(outstanding).Key.Name);
    }

    /// <summary>An interval no timer can represent would end the whole shard, so it is refused at registration.</summary>
    /// <param name="option">The option that is out of range.</param>
    [Theory]
    [InlineData(nameof(WorkloadOptions.PollInterval))]
    [InlineData(nameof(WorkloadOptions.BackstopInterval))]
    [InlineData(nameof(WorkloadOptions.MaximumFailureDelay))]
    public void ShouldRefuseRegistrationGivenIntervalBeyondTimerRange(string option)
    {
        // Arrange
        var descriptor = new WorkloadLifecycleDescriptor(static _ => throw new InvalidOperationException());

        // Act
        var refused = Record.Exception(() => new WorkloadRegistration(descriptor, "processor", WorkloadScope.Global, options =>
        {
            if (option == nameof(WorkloadOptions.PollInterval))
                options.PollInterval = TimeSpan.MaxValue;
            else if (option == nameof(WorkloadOptions.BackstopInterval))
                options.BackstopInterval = TimeSpan.MaxValue;
            else
                options.MaximumFailureDelay = TimeSpan.MaxValue;
        }));

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(refused);
    }

    /// <summary>
    ///     A shard stops starting work while the whole worker is full. Capacity that frees for other
    ///     dependencies must start it again right away, although its own waiting pass stays blocked.
    /// </summary>
    [Fact]
    public async Task ShouldStartOtherWorkGivenCapacityFreesWhileOnePassStaysBlocked()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(2, clock, dependencyCapacities: [new WorkerDependencyCapacity("scarce", 1)]);
        using var scarce = await gate.EnterAsync(["scarce"], false, ct);
        var other = await gate.EnterAsync([], false, ct);
        var blocked = new WorkloadIdentity("blocked");
        var free = new WorkloadIdentity("free");
        var membership = new WorkloadPartition([blocked], blocked.Equals);
        var reconciled = 0;
        var ran = Signal();
        var run = new ShardDispatch(gate.Turns, clock, TimeSpan.FromSeconds(1)).RunAsync(() =>
        {
            _ = Interlocked.Increment(ref reconciled);
            return Volatile.Read(ref membership);
        }, (key, _, _) =>
        {
            string[] dependencies = key == blocked ? ["scarce"] : [];
            var turn = new DispatchTurn(gate, dependencies);
            var assignment = new ShardDispatch.Assignment(async (woken, token) =>
            {
                using var permit = await turn.WaitAsync(gate.EnterAsync(dependencies, woken, token));

                if (key == free)
                    _ = ran.TrySetResult();

                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }, static _ => ValueTask.CompletedTask);
            return assignment with { Turn = turn };
        }, owner.Token);
        await WaitUntilAsync(() => gate.ObserveWorker().Queued == 1, ct);
        // Let the driver see that its pass is waiting before there is anything else to start.
        await Task.Delay(100, ct);
        Volatile.Write(ref membership, new WorkloadPartition([blocked, free], static _ => true));
        var before = Volatile.Read(ref reconciled);
        await AdvanceUntilAsync(clock, () => Volatile.Read(ref reconciled) >= before + 2, ct);
        await Task.Delay(100, ct);
        var early = ran.Task.IsCompleted;
        var queuedBefore = gate.ObserveWorker().Queued;

        // Act
        other.Dispose();
        var started = await Record.ExceptionAsync(() => ran.Task.WaitAsync(TimeSpan.FromSeconds(2), ct));
        await owner.CancelAsync();
        await run.WaitAsync(Bound, ct);

        // Assert
        Assert.False(early);
        Assert.Equal(1, queuedBefore);
        Assert.Null(started);
    }

    /// <summary>A shard that fails stops its running passes at once, even if an earlier cleanup is stuck.</summary>
    [Fact]
    public async Task ShouldCancelRunningPassesGivenShardFailsDuringStuckCleanup()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var removed = new WorkloadIdentity("removed");
        var running = new WorkloadIdentity("running");
        var failing = new WorkloadIdentity("failing");
        var membership = new WorkloadPartition([removed, running, failing], static _ => true);
        var started = new CountdownEvent(3);
        var cleaning = Signal();
        var release = Signal();
        var fail = Signal();
        var cancelled = Signal();
        var run = new ShardDispatch(new PassGate(3), clock, TimeSpan.FromSeconds(1)).RunAsync(
            () => Volatile.Read(ref membership), (key, wake, ownership) => new(async (woken, token) =>
            {
                _ = started.Signal();

                if (key == failing)
                {
                    await fail.Task;
                    throw new InvalidOperationException("The shard cannot continue.");
                }

                if (key == running)
                {
                    await using var observed = token.Register(() => cancelled.TrySetResult());
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }

                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }, async saveTime =>
            {
                if (key != removed)
                    return;

                _ = cleaning.TrySetResult();
                await release.Task;
            }), ct);
        await WaitUntilAsync(() => started.IsSet, ct);
        Volatile.Write(ref membership, new WorkloadPartition([running, failing], key => key != removed));
        await AdvanceUntilAsync(clock, () => cleaning.Task.IsCompleted, ct);

        // Act
        fail.SetResult();
        var stopped = await Record.ExceptionAsync(() => cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), ct));
        release.SetResult();
        var failure = await Record.ExceptionAsync(() => run.WaitAsync(Bound, ct));

        // Assert
        Assert.Null(stopped);
        Assert.Equal("The shard cannot continue.", Assert.IsType<InvalidOperationException>(failure).Message);
    }

    /// <summary>
    ///     Schema preparations wait for each other, so the worker bounds how many are in progress. One more is
    ///     put off without using up attempts or keeping its permit and slot.
    /// </summary>
    [Fact]
    public async Task ShouldPutPreparationOffGivenTooManyInProgress()
    {
        // Arrange
        const int preparing = 64;
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var provider = WorkloadLifecycleTestHost.Create();
        var admission = new WorkerAdmission(preparing + 1, clock);

        for (var index = 0; index < preparing; index++)
        {
            await admission.Turns.EnterAsync(false, ct);
            admission.Turns.Leave();
            _ = admission.Turns.TryBeginPreparation(preparing);
        }

        var prepared = 0;
        WorkloadLifecycleDescriptor? descriptor = null;
        descriptor = new WorkloadLifecycleDescriptor(async _ =>
        {
            await descriptor!.LastPassOptions!.VersionOwner!.PrepareSeparately!(() =>
            {
                prepared++;
                return ValueTask.CompletedTask;
            });
            return default;
        })
        {
            ProjectionIdentity = CheckpointIdentity.ForVersion("rebuild", EventStreamPattern.ForPattern("test", "events"), 1)
        };
        var registration = new WorkloadRegistration(descriptor, "rebuild", WorkloadScope.Global,
            static options => options.FailureAttemptLimit = 1);
        var turn = new DispatchTurn(admission, registration.Dependencies);
        var worker = new WorkerRuntime(provider.GetRequiredService<IServiceScopeFactory>(), admission, clock, null, null, null, null);
        var workload = new WorkloadRunner(worker, null).Declare(registration);
        var assignment = workload.Assign!(new WorkloadIdentity("rebuild"), static () => { }, new WorkloadOwnership(ct))!;

        // Act
        await admission.Turns.EnterAsync(false, ct);
        assignment.Turn!.Begin(admission.Turns, static () => { });
        var deferred = await assignment.Step(false, ct);
        assignment.Turn.End();
        var whileFull = prepared;
        admission.Turns.EndPreparation();
        await admission.Turns.EnterAsync(false, ct);
        assignment.Turn.Begin(admission.Turns, static () => { });
        _ = await assignment.Step(false, ct);
        assignment.Turn.End();
        await assignment.End(TimeSpan.Zero);

        // Assert
        Assert.InRange(deferred.Delay, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        Assert.Equal(0, whileFull);
        Assert.Equal(1, prepared);
        Assert.Equal(0, admission.ObserveWorker().InFlight);
    }

    /// <summary>A host that gives up starting does not have to wait for the remaining registrations to be checked.</summary>
    [Fact]
    public async Task ShouldStopValidationGivenStartupIsCancelled()
    {
        // Arrange
        await using var provider = WorkloadLifecycleTestHost.Create();
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var validated = 0;
        var descriptor = new WorkloadLifecycleDescriptor(static _ => default, validate: () =>
        {
            validated++;
            startup.Cancel();
        });
        WorkloadRegistration[] processors = [.. Enumerable.Range(0, 3)
            .Select(index => new WorkloadRegistration(descriptor, $"processor-{index}", WorkloadScope.Global, null))];
        using var worker = new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), processors,
            provider.GetRequiredService<IServiceProviderIsService>(), [], partitionCoordinators: [new LocalShard()]);

        // Act
        var stopped = await Record.ExceptionAsync(() => worker.StartingAsync(startup.Token));

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(stopped);
        Assert.Equal(1, validated);
    }

    static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Bound);

        while (!condition())
            await Task.Delay(2, deadline.Token);
    }

    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task AdvanceUntilAsync(ManualTestClock clock, Func<bool> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Bound);

        while (!condition())
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(2, deadline.Token);
        }
    }

    sealed class FailingSampler : IWorkerHostPressureSampler
    {
        int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public WorkerHostPressureSample Sample()
        {
            _ = Interlocked.Increment(ref _calls);
            throw new IOException("The control group is unreadable.");
        }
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
