namespace Cntryl.Portia;

/// <summary>Exercises durable-work admission while the worker is short of memory.</summary>
public sealed class WorkerMemoryAdmissionTests
{
    const long MiB = 1024 * 1024;

    /// <summary>Above the emergency reserve each release makes another pass eligible immediately.</summary>
    [Fact]
    public async Task ShouldKeepAdmittingOnePassGivenSustainedCriticalMemory()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var gate = new WorkerAdmission(4, new ManualTestClock());
        var held = await gate.EnterAsync([], false, ct);

        // Act
        gate.ObserveHostPressure(Memory(20));
        var first = gate.EnterAsync([], false, pending.Token);
        var second = gate.EnterAsync([], false, pending.Token);
        var status = gate.ObserveWorker();
        var limits = gate.LimitProcessing(ProjectionRunOptions.Default);
        held.Dispose();
        var firstAdmitted = gate.ObserveWorker().InFlight == 1;
        var secondWaited = !second.IsCompleted;

        if (firstAdmitted)
            (await first).Dispose();

        var secondAdmitted = gate.ObserveWorker().InFlight == 1;

        if (secondAdmitted)
            (await second).Dispose();

        await pending.CancelAsync();

        // Assert
        Assert.Equal(1, status.Target);
        Assert.Equal("host_memory_critical", status.Reason);
        Assert.Equal(32, limits.MaxBatchSize);
        Assert.Equal(32, limits.MaxEventsPerPass);
        Assert.True(firstAdmitted);
        Assert.True(secondWaited);
        Assert.True(secondAdmitted);
    }

    /// <summary>Only repeated, trusted evidence can reopen admissions after the reserve runs out.</summary>
    [Fact]
    public void ShouldKeepEmergencyStopGivenMissingEvidenceUntilTwoFreshSamples()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        gate.ObserveHostPressure(Memory(7));

        // Act
        clock.Advance(TimeSpan.FromMinutes(10));

        for (var index = 0; index < 31; index++)
            gate.ObserveMissingSample();

        var missing = gate.ObserveWorker();
        gate.ObserveHostPressure(Memory(18));
        var checking = gate.ObserveWorker();
        gate.ObserveHostPressure(Memory(18));
        var resumed = gate.ObserveWorker();

        // Assert
        Assert.Equal(0, missing.Target);
        Assert.Equal("host_memory_emergency", missing.Reason);
        Assert.Equal(0, checking.Target);
        Assert.Equal(1, resumed.Target);
        Assert.Equal("host_memory_critical", resumed.Reason);
    }

    /// <summary>Giving back a logical permit does not release memory the work still holds.</summary>
    [Fact]
    public async Task ShouldWaitForScopeCleanupGivenStalledWorkAndCriticalMemory()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        var held = await gate.EnterAsync([], false, ct);
        gate.ObserveHostPressure(Memory(20));
        var waiting = gate.EnterAsync([], true, pending.Token);

        // Act
        clock.Advance(gate.StallThreshold);
        gate.ReleaseStalled();
        var admittedBeforeCleanup = waiting.IsCompleted;
        held.Dispose();
        var admittedAfterCleanup = gate.ObserveWorker().InFlight == 1;

        if (admittedAfterCleanup)
            (await waiting).Dispose();

        await pending.CancelAsync();

        // Assert
        Assert.False(admittedBeforeCleanup);
        Assert.True(admittedAfterCleanup);
    }

    /// <summary>A live limit increase can raise the target above the memory-constrained starting value.</summary>
    [Fact]
    public void ShouldRaiseAutomaticTargetGivenContainerLimitIncreases()
    {
        // Arrange
        var clock = new ManualTestClock();
        var sampler = new RuntimeWorkerHostPressureSampler(static () => (512 * MiB, 490 * MiB), static () => (2, 1));
        var gate = WorkerAdmission.Create(null, sampler, clock, null);
        var initial = gate.ObserveWorker();

        // Act
        for (var index = 0; index < 4; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            gate.ObserveHostPressure(new WorkerHostPressureSample(2, 534 * MiB, 1024 * MiB, false, false));
        }

        var recovered = gate.ObserveWorker();

        // Assert
        Assert.Equal(1, initial.Target);
        Assert.Equal(4, recovered.Maximum);
        Assert.Equal(4, recovered.Target);
    }

    /// <summary>A successful collection can avert both a reduction and an emergency stop.</summary>
    [Fact]
    public void ShouldKeepFullTargetGivenReclaimRestoresHeadroom()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        var collections = 0;
        var sampler = new TestSampler(() => collections == 0 ? Memory(4) : Healthy());
        var monitor = new HostPressureMonitor(gate, sampler, clock, null, new HostMemoryReclaimer(clock, () => collections++));

        // Act
        monitor.SampleNow(TestContext.Current.CancellationToken);
        var status = gate.ObserveWorker();

        // Assert
        Assert.Equal(1, collections);
        Assert.Equal(4, status.Target);
        Assert.Equal("configured", status.Reason);
    }

    /// <summary>Persistent live charges permit serial work while fruitless collections back off on elapsed time.</summary>
    [Fact]
    public void ShouldBackOffGivenReclaimFreesLittleHeadroom()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        var sampler = new TestSampler(static () => Memory(20));
        var collections = 0;
        var reclaimer = new HostMemoryReclaimer(clock, () => collections++);
        var monitor = new HostPressureMonitor(gate, sampler, clock, null, reclaimer);
        var otherHost = new HostPressureMonitor(new WorkerAdmission(4, clock), sampler, clock, null, reclaimer);

        // Act
        monitor.SampleNow(ct);
        clock.SetBack(TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromSeconds(59));
        otherHost.SampleNow(ct);
        var beforeRetry = collections;
        clock.Advance(TimeSpan.FromSeconds(1));
        monitor.SampleNow(ct);
        clock.Advance(TimeSpan.FromSeconds(119));
        monitor.SampleNow(ct);
        var secondCooldown = collections;
        clock.Advance(TimeSpan.FromSeconds(1));
        monitor.SampleNow(ct);

        // Assert
        Assert.Equal(1, beforeRetry);
        Assert.Equal(2, secondCooldown);
        Assert.Equal(3, collections);
        Assert.Equal(1, gate.ObserveWorker().Target);
    }

    /// <summary>GC-only observations can restrict batches to serial processing without stopping starts.</summary>
    [Fact]
    public void ShouldKeepSerialAdmissionGivenOnlyGcHeadroomIsKnown()
    {
        // Arrange
        var gate = new WorkerAdmission(4, new ManualTestClock());
        var sample = new WorkerHostPressureSample(2, 0, 512 * MiB, true, false, cpuThrottled: false,
            trustedMemoryHeadroom: false);

        // Act
        gate.ObserveHostPressure(sample);
        var status = gate.ObserveWorker();

        // Assert
        Assert.Equal(1, status.Target);
        Assert.Equal("host_memory_critical", status.Reason);
    }

    /// <summary>A shard that has stopped waiting releases its signal even while capacity stays at zero.</summary>
    [Fact]
    public void ShouldForgetDepartedShardGivenCapacityReopensLater()
    {
        // Arrange
        var gate = new WorkerAdmission(4, new ManualTestClock());
        gate.ObserveHostPressure(Memory(7));
        var departedSignals = 0;
        var waitingSignals = 0;
        Action departed = () => departedSignals++;
        gate.WhenNotFull(departed);
        gate.WhenNotFull(() => waitingSignals++);

        // Act
        gate.StopWatchingCapacity(departed);
        gate.ObserveHostPressure(Healthy());
        gate.ObserveHostPressure(Healthy());

        // Assert
        Assert.Equal(0, departedSignals);
        Assert.Equal(1, waitingSignals);
    }

    static WorkerHostPressureSample Healthy() => new(2, 350 * MiB, 512 * MiB, false, false);

    static WorkerHostPressureSample Memory(long available) => new(2, available * MiB, 512 * MiB, true, false);

    sealed class TestSampler(Func<WorkerHostPressureSample> sample) : IWorkerHostPressureSampler
    {
        public WorkerHostPressureSample Sample() => sample();
    }
}
