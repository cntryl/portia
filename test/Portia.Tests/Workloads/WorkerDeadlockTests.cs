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

    /// <summary>A scheduled request can wait for a processor too.</summary>
    [Fact]
    public async Task ShouldAdmitProcessorGivenScheduledRequestHoldsTheLastSlot()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(1, clock);
        using var schedule = ((IScheduledRequestAdmission)gate).TryEnterSchedule();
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

    /// <summary>A memory pause frees nothing once no work is running, so it cannot wait for memory forever.</summary>
    [Fact]
    public async Task ShouldAdmitOneAtATimeGivenMemoryStaysCriticalWithNothingRunning()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        var critical = new WorkerHostPressureSample(4, 1, 1024, false, false);
        var running = await gate.EnterAsync([], false, ct);
        gate.ObserveHostPressure(critical);
        var first = gate.EnterAsync([], false, ct);
        var second = gate.EnterAsync([], false, ct);

        // Act
        clock.Advance(gate.StallThreshold);
        gate.ObserveHostPressure(critical);
        var whileRunning = first.IsCompleted;
        running.Dispose();
        gate.ObserveHostPressure(critical);
        var justDrained = first.IsCompleted;
        clock.Advance(gate.StallThreshold);
        gate.ObserveHostPressure(critical);
        var admitted = await Record.ExceptionAsync(() => first.WaitAsync(TimeSpan.FromSeconds(2), ct));
        gate.ObserveHostPressure(critical);
        var both = second.IsCompleted;

        // Assert
        Assert.False(whileRunning);
        Assert.False(justDrained);
        Assert.Null(admitted);
        Assert.False(both);
        Assert.Equal("host_memory_critical", gate.ObserveWorker().Reason);
    }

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
