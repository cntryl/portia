namespace Cntryl.Portia;

/// <summary>Worker admission reserves each required dependency together.</summary>
public sealed class WorkerAdmissionTests
{
    /// <summary>Near exhaustion stops new admission until current memory headroom recovers.</summary>
    [Fact]
    public async Task ShouldPauseAdmissionGivenCriticalMemoryPressure()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(2, clock);
        var ct = TestContext.Current.CancellationToken;
        var critical = new WorkerHostPressureSample(1, 16L * 1024 * 1024, 512L * 1024 * 1024, true, false);

        // Act
        gate.ObserveHostPressure(critical);
        var waiting = gate.EnterAsync([], false, ct);
        var admittedWhileCritical = waiting.IsCompleted;
        clock.Advance(TimeSpan.FromSeconds(2));
        gate.ObserveHostPressure(new WorkerHostPressureSample(1, 256L * 1024 * 1024, 512L * 1024 * 1024, false, false));
        using var permit = await waiting.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.False(admittedWhileCritical);
    }

    /// <summary>Low headroom pauses admission even when a sampler omits the pressure flag.</summary>
    [Fact]
    public void ShouldPauseAdmissionGivenLowHeadroomWithoutPressureFlag()
    {
        // Arrange
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var low = new WorkerHostPressureSample(
            2, 16L * 1024 * 1024, 512L * 1024 * 1024,
            false, false);

        // Act
        gate.ObserveHostPressure(low);
        var observation = gate.ObserveWorker();

        // Assert
        Assert.Equal(0, observation.Target);
        Assert.Equal("host_memory_critical", observation.Reason);
    }

    /// <summary>Critical memory recovery holds a hysteresis band before another pause can occur.</summary>
    [Fact]
    public void ShouldHoldRecoveryBandGivenMemoryPressureFlaps()
    {
        // Arrange
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var critical = new WorkerHostPressureSample(
            2, 16L * 1024 * 1024, 512L * 1024 * 1024,
            true, false);
        var nearLimit = new WorkerHostPressureSample(
            2, 40L * 1024 * 1024, 512L * 1024 * 1024,
            true, false);
        var recovered = new WorkerHostPressureSample(
            2, 60L * 1024 * 1024, 512L * 1024 * 1024,
            false, false);

        // Act
        gate.ObserveHostPressure(critical);
        gate.ObserveHostPressure(nearLimit);
        var paused = gate.ObserveWorker();
        gate.ObserveHostPressure(recovered);
        var recovering = gate.ObserveWorker();
        gate.ObserveHostPressure(critical);
        var flapped = gate.ObserveWorker();

        // Assert
        Assert.Equal(0, paused.Target);
        Assert.Equal(1, recovering.Target);
        Assert.Equal(0, flapped.Target);
    }

    /// <summary>A small host's derived ceiling also bounds its dependency budgets.</summary>
    [Fact]
    public async Task ShouldDeriveTheWorkerCeilingGivenAConstrainedHost()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IWorkerHostPressureSampler>(new RuntimeWorkerHostPressureSampler(
            static () => (512L * 1024 * 1024, 225L * 1024 * 1024)));
        await using var provider = services.BuildServiceProvider();

        // Act
        var admission = WorkerAdmission.Create(provider);
        var budget = admission.Observe([WorkerAdmission.Projections]).Single();

        // Assert
        Assert.Equal(2, admission.Maximum);
        Assert.Equal(2, admission.ObserveWorker().Target);
        Assert.Equal(2, budget.Maximum);
    }

    /// <summary>A half-CPU cgroup quota bounds admission below the host processor count.</summary>
    [Fact]
    public void ShouldDeriveTheWorkerCeilingGivenHalfCpuQuota()
    {
        // Arrange
        const long megabyte = 1024 * 1024;
        var sampler = new RuntimeWorkerHostPressureSampler(
            static () => (512 * megabyte, 128 * megabyte),
            static () => (50000L, 100000L));

        // Act
        var sample = sampler.Sample();
        var ceiling = sample.RecommendedConcurrency(64);

        // Assert
        Assert.Equal(1, sample.AvailableProcessorCount);
        Assert.Equal(2, ceiling);
    }

    /// <summary>A sustained CPU-throttling sample reduces the worker ceiling.</summary>
    [Fact]
    public void ShouldReduceAdmissionGivenSustainedCpuThrottling()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(8, clock);
        var throttled = new WorkerHostPressureSample(
            2, 400L * 1024 * 1024, 512L * 1024 * 1024,
            false, false, cpuThrottled: true);

        // Act
        gate.ObserveHostPressure(throttled);
        gate.ObserveHostPressure(throttled);
        var observation = gate.ObserveWorker();

        // Assert
        Assert.Equal(4, observation.Target);
        Assert.Equal("host_cpu_throttling", observation.Reason);
    }

    /// <summary>A cgroup CPU-throttling sample is visible to host admission.</summary>
    [Fact]
    public void ShouldReportCpuThrottlingGivenCgroupSample()
    {
        // Arrange
        const long megabyte = 1024 * 1024;
        var sampler = new RuntimeWorkerHostPressureSampler(
            static () => (512 * megabyte, 128 * megabyte),
            static () => (50000L, 100000L),
            static () => true);

        // Act
        var sample = sampler.Sample();

        // Assert
        Assert.True(sample.CpuThrottled);
    }

    /// <summary>A growing leaf cgroup counter remains visible despite a larger ancestor counter.</summary>
    [Fact]
    public void ShouldDetectLeafCpuThrottlingGivenLargeAncestorCounter()
    {
        // Arrange
        const long megabyte = 1024 * 1024;
        var stats = new Dictionary<string, long>
        {
            ["ancestor"] = 1_000_000,
            ["leaf"] = 0
        };
        var sampler = new RuntimeWorkerHostPressureSampler(
            static () => (512 * megabyte, 128 * megabyte),
            static () => (50000L, 100000L),
            sampleCpuStats: () => stats);

        // Act
        var first = sampler.Sample();
        stats["leaf"] = 20_000;
        var second = sampler.Sample();

        // Assert
        Assert.False(first.CpuThrottled);
        Assert.True(second.CpuThrottled);
    }

    /// <summary>A small Cassie pool bounds concurrent projection passes before it starts refusing work.</summary>
    [Fact]
    public async Task ShouldBoundProjectionAdmissionGivenSmallCassiePool()
    {
        // Arrange
        var clock = new ManualTestClock();
        var classifier = new CapacityClassifier(static (_, _) => WorkerAdmission.Projections,
            PoolSize: 1, Dependency: WorkerAdmission.Projections);
        var gate = new WorkerAdmission(8, clock, [classifier]);
        var ct = TestContext.Current.CancellationToken;
        var first = await gate.EnterAsync([WorkerAdmission.Projections], false, ct);

        // Act
        var second = gate.EnterAsync([WorkerAdmission.Projections], false, ct);
        var secondAdmittedBeforeRelease = second.IsCompleted;
        first.Dispose();
        using var next = await second.WaitAsync(TimeSpan.FromSeconds(2), ct);
        var budget = gate.Observe([WorkerAdmission.Projections]).Single();

        // Assert
        Assert.False(secondAdmittedBeforeRelease);
        Assert.Equal(1, budget.Target);
    }

    /// <summary>Provider capacity feedback cannot recover above the Cassie connection pool limit.</summary>
    [Fact]
    public async Task ShouldKeepProjectionRecoveryWithinCassiePoolGivenQueuedDemand()
    {
        // Arrange
        var clock = new ManualTestClock();
        var classifier = new CapacityClassifier(static (_, _) => WorkerAdmission.Projections,
            PoolSize: 2, Dependency: WorkerAdmission.Projections);
        var gate = new WorkerAdmission(8, clock, [classifier]);
        var ct = TestContext.Current.CancellationToken;
        var active = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => gate.EnterAsync([WorkerAdmission.Projections], false, ct)));
        var queued = Enumerable.Range(0, 3)
            .Select(_ => gate.EnterAsync([WorkerAdmission.Projections], false, ct)).ToArray();

        // Act
        active[0].Pressure(WorkerAdmission.Projections);
        active[0].Dispose();
        active[1].Dispose();
        var next = await queued[0].WaitAsync(TimeSpan.FromSeconds(2), ct);
        clock.Advance(TimeSpan.FromSeconds(3));
        next.Succeed();
        var target = gate.Observe([WorkerAdmission.Projections]).Single().Target;
        next.Dispose();

        foreach (var task in queued.Skip(1))
        {
            using var permit = await task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }


        // Assert
        Assert.Equal(2, target);
    }

    /// <summary>A larger peer target cannot raise a projection budget above the local Cassie pool.</summary>
    [Fact]
    public void ShouldKeepProjectionPoolLimitGivenLargerFleetHint()
    {
        // Arrange
        var clock = new ManualTestClock();
        var classifier = new CapacityClassifier(static (_, _) => WorkerAdmission.Projections,
            PoolSize: 1, Dependency: WorkerAdmission.Projections);
        var gate = new WorkerAdmission(8, clock, [classifier]);
        gate.Register([WorkerAdmission.Projections]);
        var peers = new Dictionary<string, PeerTarget>
        {
            [WorkerAdmission.Projections] = new(8, clock.GetUtcNow())
        };

        // Act
        gate.Align(peers, joining: true);
        var target = gate.Observe([WorkerAdmission.Projections]).Single().Target;

        // Assert
        Assert.Equal(1, target);
    }

    /// <summary>An application-owned pool caps its matching dependency budget.</summary>
    [Fact]
    public void ShouldBoundApplicationDependencyGivenSmallPool()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton(new PortiaWorkerOptions { MaxConcurrentPasses = 8 });
        _ = services.AddSingleton(new WorkerDependencyCapacity("catalog.pool", 2));
        using var provider = services.BuildServiceProvider();

        // Act
        var gate = WorkerAdmission.Create(provider);
        var budget = gate.Observe(["catalog.pool"]).Single();

        // Assert
        Assert.Equal(2, budget.Target);
        Assert.Equal("dependency_capacity", budget.Reason);
    }

    /// <summary>Fleet hints cannot raise an application dependency above its local pool.</summary>
    [Fact]
    public void ShouldKeepApplicationDependencyLimitGivenLargerFleetHint()
    {
        // Arrange
        var clock = new ManualTestClock();
        var services = new ServiceCollection();
        _ = services.AddSingleton(new PortiaWorkerOptions { MaxConcurrentPasses = 8 });
        _ = services.AddSingleton(new WorkerDependencyCapacity("catalog.pool", 2));
        _ = services.AddSingleton<TimeProvider>(clock);
        using var provider = services.BuildServiceProvider();
        var gate = WorkerAdmission.Create(provider);
        var peers = new Dictionary<string, PeerTarget>
        {
            ["catalog.pool"] = new(8, clock.GetUtcNow())
        };

        // Act
        gate.Align(peers, joining: true);
        var budget = gate.Observe(["catalog.pool"]).Single();

        // Assert
        Assert.Equal(2, budget.Target);
    }

    /// <summary>An application-owned pool signal reduces only its named dependency.</summary>
    [Fact]
    public async Task ShouldReduceApplicationDependencyGivenPoolExhaustion()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton(new PortiaWorkerOptions { MaxConcurrentPasses = 8 });
        _ = services.AddSingleton(new WorkerDependencyCapacity("catalog.pool", 4,
            static error => error is CatalogPoolFullException, duringHandling: true));
        using var provider = services.BuildServiceProvider();
        var gate = WorkerAdmission.Create(provider);
        var ct = TestContext.Current.CancellationToken;
        var checkpoint = new CheckpointIdentity("catalog", EventStreamPattern.ForPattern("test", "catalog"));
        var failure = new ProcessorFailureException(checkpoint, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, innerException: new CatalogPoolFullException());
        using var permit = await gate.EnterAsync(["catalog.pool"], false, ct);
        _ = gate.Observe(["unrelated.pool"]);

        // Act
        permit.Fail(failure);
        var target = gate.Observe(["catalog.pool"]).Single().Target;

        // Assert
        Assert.Equal(2, target);
        Assert.Equal(4, gate.Observe(["unrelated.pool"]).Single().Target);
    }

    /// <summary>An unrelated provider classifier does not mask an application dependency refusal.</summary>
    [Fact]
    public async Task ShouldApplyApplicationCapacityGivenUnmatchedProviderClassification()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton(new PortiaWorkerOptions { MaxConcurrentPasses = 8 });
        _ = services.AddSingleton(new WorkerDependencyCapacity("catalog.pool", 4,
            static error => error is IOException, duringHandling: true));
        _ = services.AddSingleton(new CapacityClassifier(static (error, _) =>
            error is IOException ? "other.pool" : null, DuringHandling: true));
        using var provider = services.BuildServiceProvider();
        var gate = WorkerAdmission.Create(provider);
        var ct = TestContext.Current.CancellationToken;
        var checkpoint = new CheckpointIdentity("catalog", EventStreamPattern.ForPattern("test", "catalog"));
        var failure = new ProcessorFailureException(checkpoint, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, innerException: new IOException());
        using var permit = await gate.EnterAsync(["catalog.pool"], false, ct);

        // Act
        permit.Fail(failure);
        var target = gate.Observe(["catalog.pool"]).Single().Target;

        // Assert
        Assert.Equal(2, target);
    }

    /// <summary>Current container usage is visible between garbage collections.</summary>
    [Fact]
    public void ShouldReportMemoryPressureGivenLowContainerHeadroom()
    {
        // Arrange
        const long megabyte = 1024 * 1024;
        var sampler = new RuntimeWorkerHostPressureSampler(static () => (512 * megabyte, 455 * megabyte));

        // Act
        var sample = sampler.Sample();

        // Assert
        Assert.Equal(512 * megabyte, sample.MemoryLimitBytes);
        Assert.Equal(57 * megabyte, sample.AvailableMemoryBytes);
        Assert.True(sample.MemoryPressure);
    }

    /// <summary>A worker at its minimum still sheds schedule firings during sustained pressure.</summary>
    [Fact]
    public void ShouldSkipScheduleGivenSustainedHostPressureAndAnIdleWorker()
    {
        // Arrange
        var gate = new WorkerAdmission(1, new ManualTestClock());
        IScheduledRequestAdmission schedules = gate;
        var pressure = new WorkerHostPressureSample(1, 50, 512, true, false);
        gate.ObserveHostPressure(pressure);
        gate.ObserveHostPressure(pressure);

        // Act
        using var permit = schedules.TryEnterSchedule();
        var observation = gate.ObserveWorker();

        // Assert
        Assert.Null(permit);
        Assert.Equal("host_memory", observation.Reason);
    }

    /// <summary>Host pressure reduces admission without cancelling passes already running.</summary>
    [Fact]
    public async Task ShouldDrainAtReducedTargetGivenSustainedHostPressure()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(8, clock);
        var ct = TestContext.Current.CancellationToken;
        var active = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => gate.EnterAsync([], false, ct)));
        var queued = gate.EnterAsync([], false, ct);
        var pressure = new WorkerHostPressureSample(2, 64, 512, true, false);

        // Act
        gate.ObserveHostPressure(pressure);
        gate.ObserveHostPressure(pressure);
        var pressured = gate.ObserveWorker();
        var admittedBeforeDrain = queued.IsCompleted;

        // Assert
        Assert.Equal(4, pressured.Target);
        Assert.Equal(8, pressured.InFlight);
        Assert.False(admittedBeforeDrain);

        foreach (var permit in active)
            permit.Dispose();

        (await queued.WaitAsync(TimeSpan.FromSeconds(2), ct)).Dispose();
    }

    /// <summary>Healthy observations restore one worker slot per recovery interval.</summary>
    [Fact]
    public void ShouldRecoverOneSlotPerIntervalGivenHealthyHostSamples()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(8, clock);
        var pressure = new WorkerHostPressureSample(2, 64, 512, true, true);
        gate.ObserveHostPressure(pressure);
        gate.ObserveHostPressure(pressure);
        var healthy = new WorkerHostPressureSample(2, 400, 512, false, false);

        // Act
        clock.Advance(TimeSpan.FromSeconds(1));
        gate.ObserveHostPressure(healthy);
        var firstRecovery = gate.ObserveWorker().Target;
        clock.Advance(TimeSpan.FromSeconds(1));
        gate.ObserveHostPressure(healthy);
        var secondRecovery = gate.ObserveWorker().Target;

        // Assert
        Assert.Equal(5, firstRecovery);
        Assert.Equal(6, secondRecovery);
    }

    /// <summary>Fresh pass limits scale with reduced host admission and never reach zero.</summary>
    [Fact]
    public void ShouldReduceFreshPassLimitsGivenHostPressure()
    {
        // Arrange
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var pressure = new WorkerHostPressureSample(2, 64, 512, true, false);
        var processing = new ProjectionRunOptions { MaxBatchSize = 3, MaxEventsPerPass = 5 };
        gate.ObserveHostPressure(pressure);
        gate.ObserveHostPressure(pressure);

        // Act
        var reduced = gate.LimitProcessing(processing);

        // Assert
        Assert.Equal(1, reduced.MaxBatchSize);
        Assert.Equal(2, reduced.MaxEventsPerPass);
    }

    /// <summary>A saturated communications provider cannot hold a storage permit while queued.</summary>
    [Fact]
    public async Task ShouldSkipBlockedDependencyGivenIndependentDemand()
    {
        // Arrange
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var ct = TestContext.Current.CancellationToken;
        var held = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => gate.EnterAsync(["sms"], false, ct)));
        var blocked = gate.EnterAsync(["sms", "events"], false, ct);

        // Act
        var readers = Enumerable.Range(0, 4).Select(_ => gate.EnterAsync(["events"], false, ct)).ToArray();

        // Assert
        Assert.False(blocked.IsCompleted);
        Assert.All(readers, reader => Assert.True(reader.IsCompletedSuccessfully));

        foreach (var permit in held.Concat(await Task.WhenAll(readers)))
            permit.Dispose();

        (await blocked).Dispose();
    }

    /// <summary>One burst drains to half and recovers one permit after cooldown.</summary>
    [Fact]
    public async Task ShouldDrainAndRecoverGivenConcurrentCapacityFailures()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(8, clock);
        var ct = TestContext.Current.CancellationToken;
        Task<WorkerAdmission.Permit> Enter() => gate.EnterAsync(["events"], false, ct);
        var held = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Enter()));
        var queue = Enumerable.Range(0, 4).Select(_ => Enter()).ToArray();

        // Act
        held[0].Pressure("events");
        held[0].Dispose();
        held[1].Pressure("events");
        held[1].Dispose();
        var draining = queue.Count(task => task.IsCompleted);
        held[2].Dispose();
        held[3].Dispose();
        await Task.WhenAll(queue.Take(2)).WaitAsync(TimeSpan.FromSeconds(2), ct);
        var reduced = queue.Count(task => task.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(3));
        (await queue[0]).Succeed();
        (await queue[0]).Dispose();

        // Assert
        Assert.Equal(0, draining);
        Assert.Equal(2, reduced);
        await Task.WhenAll(queue).WaitAsync(TimeSpan.FromSeconds(2), ct);

        foreach (var permit in await Task.WhenAll(queue))
            permit.Dispose();
    }

    /// <summary>Continuous wakeups cannot starve ordinary catch-up.</summary>
    [Fact]
    public async Task ShouldServePollGivenEightConsecutiveWakeups()
    {
        // Arrange
        var gate = new WorkerAdmission(1, new ManualTestClock());
        var ct = TestContext.Current.CancellationToken;
        var initial = await gate.EnterAsync([], false, ct);
        var ordinary = gate.EnterAsync([], false, ct);
        var urgent = Enumerable.Range(0, 9).Select(_ => gate.EnterAsync([], true, ct)).ToArray();

        // Act
        initial.Dispose();

        foreach (var pass in urgent.Take(8))
            (await pass.WaitAsync(TimeSpan.FromSeconds(2), ct)).Dispose();

        var next = await Task.WhenAny(ordinary, urgent[8]);

        // Assert
        Assert.Same(ordinary, next);
        (await ordinary).Dispose();
        (await urgent[8]).Dispose();
    }

    /// <summary>Reactor work using a shared checkpoint provider must respond to a busy response.</summary>
    [Fact]
    public async Task ShouldReduceCheckpointTargetGivenFitzBusy()
    {
        // Arrange
        var services = new ServiceCollection();
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://localhost:4090/ws")));
        _ = services.AddPortia().AddFitz(client, fitz => fitz.UseKvCheckpoints("kv://test/checkpoints/worker"));
        await using var provider = services.BuildServiceProvider();
        var descriptor = new WorkloadLifecycleDescriptor(_ => ValueTask.FromResult(default(ProjectionPassResult)), kind: "reactor");
        var registration = new WorkloadRegistration(descriptor, "test", WorkloadScope.Global, null);
        var gate = new WorkerAdmission(64, TimeProvider.System, provider.GetServices<CapacityClassifier>());
        using var pass = await gate.EnterAsync(registration.Dependencies, false, TestContext.Current.CancellationToken);

        // Act
        pass.Fail(new KvException("busy", "busy", null, FitzErrorCodes.KvBusy));

        // Assert
        Assert.Contains(gate.Observe(registration.Dependencies), b => b.Target == 2);
    }

    /// <summary>A revoked waiter cannot sustain demand while the queue is empty.</summary>
    [Fact]
    public async Task ShouldResetUtilizationGivenRevocationWhileQueued()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(8, clock);
        var ct = TestContext.Current.CancellationToken;
        var held = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => gate.EnterAsync(["sms"], false, ct)));
        using var stop = new CancellationTokenSource();
        var queued = gate.EnterAsync(["sms"], false, stop.Token);

        // Act
        await stop.CancelAsync();
        var failure = await Record.ExceptionAsync(() => queued);
        clock.Advance(TimeSpan.FromMinutes(1));
        var next = gate.EnterAsync(["sms"], false, ct);
        held[0].Succeed();
        var observed = gate.Observe(["sms"]).Single();

        foreach (var permit in held)
            permit.Dispose();

        (await next).Dispose();

        // Assert
        Assert.Equal(stop.Token, Assert.IsAssignableFrom<OperationCanceledException>(failure).CancellationToken);
        Assert.Equal(4, observed.Target);
        Assert.Equal(1, observed.Queued);
        Assert.Equal(0, gate.Observe(["sms"]).Single().InFlight);
    }

    /// <summary>Continuous priority demand cannot starve ordinary backstop waiters.</summary>
    [Fact]
    public async Task ShouldAdmitOrdinaryWaiterGivenContinuousPriorityDemand()
    {
        // Arrange
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var ct = TestContext.Current.CancellationToken;
        var held = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => gate.EnterAsync([], false, ct)));
        var priority = Enumerable.Range(0, 8)
            .Select(_ => gate.EnterAsync([], true, ct))
            .ToArray();
        var ordinary = gate.EnterAsync([], false, ct);

        // Act
        foreach (var permit in held)
            permit.Dispose();

        var priorityTasksCompleted = await Task.WhenAll(priority).WaitAsync(TimeSpan.FromSeconds(2), ct);

        // Assert
        Assert.Equal(8, priorityTasksCompleted.Length);

        foreach (var permit in priorityTasksCompleted)
            permit.Dispose();

        using var ordinaryPermit = await ordinary.WaitAsync(TimeSpan.FromSeconds(2), ct);
    }

    /// <summary>Reconnect or wakeup fan-out cannot grow the worker waiter table beyond the queue bound.</summary>
    [Fact]
    public async Task ShouldBoundReconnectWakeupWaitersGivenSaturatedAdmission()
    {
        // Arrange
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var ct = TestContext.Current.CancellationToken;
        var held = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => gate.EnterAsync([], false, ct)));
        var waiters = Enumerable.Range(0, 256)
            .Select(_ => gate.TryEnterAsync([], true, ct))
            .ToArray();
        var overflowCount = 0;

        // Act
        var queued = gate.ObserveWorker().Queued;

        for (var index = 0; index < 10_000 - 256; index++)
        {
            if (await gate.TryEnterAsync([], true, ct) is null)
                overflowCount++;
        }

        // Assert
        Assert.Equal(256, queued);
        Assert.Equal(10_000 - 256, overflowCount);

        foreach (var permit in held)
            permit.Dispose();

        foreach (var waiter in waiters)
        {
            using var permit = await waiter.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
    }

    /// <summary>An explicit response from a declared provider affects only that provider.</summary>
    [Fact]
    public async Task ShouldIsolateProviderPressureGivenExplicitQueueFullDuringReaction()
    {
        // Arrange
        var services = new ServiceCollection();
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://localhost:4090/ws")));
        _ = services.AddPortia().AddFitz(client);
        await using var provider = services.BuildServiceProvider();
        var gate = new WorkerAdmission(64, TimeProvider.System, provider.GetServices<CapacityClassifier>());
        var identity = new CheckpointIdentity("receipts", EventStreamPattern.ForPattern("test", "orders"));
        var busy = new QueueException("busy", "full", null, FitzErrorCodes.QueueFull);
        var failure = new ProcessorFailureException(identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, innerException: busy);
        string[] dependencies = ["events", "operations", "fitz.queue"];
        using var permit = await gate.EnterAsync(dependencies, false, TestContext.Current.CancellationToken);

        // Act
        permit.Fail(failure);

        // Assert
        Assert.Equal([4, 4, 2], gate.Observe(dependencies).Select(budget => budget.Target));
    }

    /// <summary>Re-reading the same peer sample cannot establish sustained pressure.</summary>
    [Fact]
    public void ShouldRequireNewerEvidenceGivenRepeatedLowHint()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(64, clock);
        gate.Register(["events"]);
        var hint = new Dictionary<string, PeerTarget> { ["events"] = new(1, clock.GetUtcNow()) };

        // Act
        gate.Align(hint, false);
        clock.Advance(TimeSpan.FromSeconds(1));
        gate.Align(hint, false);
        var repeated = gate.Targets()["events"];
        hint["events"] = new PeerTarget(1, clock.GetUtcNow());
        gate.Align(hint, false);

        // Assert
        Assert.Equal(4, repeated);
        Assert.Equal(3, gate.Targets()["events"]);
    }

    /// <summary>Unknown outcomes and generic handler failures do not signal capacity pressure.</summary>
    [Fact]
    public async Task ShouldKeepBudgetGivenInconclusiveFailures()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(8, new ManualTestClock(),
            [new CapacityClassifier(static (error, _) => error is IOException ? "events" : null)]);
        var identity = new CheckpointIdentity("test", EventStreamPattern.ForPattern("test", "events"));
        var inner = new IOException();
        var unknown = new ProcessorFailureException(identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Committing, innerException: inner)
        { CommitOutcomeUnknown = true };
        using var permit = await gate.EnterAsync(["events"], false, ct);

        // Act
        permit.Fail(unknown);
        permit.Fail(new TimeoutException("timeout", inner));
        permit.Fail(new OperationCanceledException("cancelled", inner));
        permit.Fail(new ProcessorFailureException(identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, innerException: inner));

        // Assert
        Assert.Equal(4, gate.Targets()["events"]);
    }

    sealed class CatalogPoolFullException : Exception;
}
