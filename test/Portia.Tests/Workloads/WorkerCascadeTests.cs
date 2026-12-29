namespace Cntryl.Portia;

/// <summary>Recovery and visibility when several workloads contend on the same worker.</summary>
public sealed class WorkerCascadeTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    /// <summary>Several failed operations must not turn a single pressure reading into sustained pressure.</summary>
    [Fact]
    public async Task ShouldRequireFreshSamplesGivenConcurrentTimeouts()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var permits = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => gate.EnterAsync([], false, ct)));
        var pressure = new WorkerHostPressureSample(4, 160, 1024, true, false);
        gate.ObserveHostPressure(pressure);

        // Act
        foreach (var permit in permits)
        {
            using (permit)
                permit.Fail(new TimeoutException());
        }

        var afterBurst = gate.ObserveWorker();
        gate.ObserveHostPressure(pressure);

        // Assert
        Assert.Equal(8, afterBurst.Target);
        Assert.Equal(4, gate.ObserveWorker().Target);
        Assert.Equal(0, afterBurst.InFlight);
    }

    /// <summary>A due failure cannot be repeatedly overtaken by the cold scan.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldResumeOverdueRetryGivenUnfinishedScan(bool churn)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var keys = Enumerable.Range(0, 64).Select(i => new WorkloadIdentity($"key{i}")).ToArray();
        var stable = new WorkloadPartition(keys, keys.Contains);
        var changed = new WorkloadPartition(keys[..^1], key => key != keys[^1]);
        var snapshots = 0;
        var count = 0;
        var passes = 0;
        var retry = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new ShardDispatch(new PassGate(1), clock, TimeSpan.FromSeconds(1));

        // Act
        var run = dispatcher.RunAsync(() => churn && ++snapshots < 60 && snapshots % 2 == 1 ? changed : stable,
            (key, _, _) => new((_, _) =>
            {
                if (key == keys[0])
                {
                    if (++count == 2)
                        _ = retry.TrySetResult(passes);

                    return ValueTask.FromResult(new ShardDispatch.Schedule(TimeSpan.FromSeconds(1)));
                }

                if (++passes < 70)
                    clock.Advance(TimeSpan.FromSeconds(1));

                return ValueTask.FromResult(new ShardDispatch.Schedule(TimeSpan.FromHours(1), WakeOnCommit: true));
            }, _ => ValueTask.CompletedTask), owner.Token);
        int overtaken;

        try
        {
            overtaken = await retry.Task.WaitAsync(Bound, ct);
        }
        finally
        {
            await owner.CancelAsync();
            await run.WaitAsync(Bound, ct);
        }

        // Assert
        Assert.InRange(overtaken, 1, 8);
    }

    /// <summary>Separate version preparation must leave the worker available to already prepared peers.</summary>
    [Fact]
    public async Task ShouldRunPeerGivenSeparateSchemaPreparation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var services = WorkloadLifecycleTestHost.Create();
        var gate = new WorkerAdmission(1, clock);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkloadLifecycleDescriptor? descriptor = null;
        descriptor = new WorkloadLifecycleDescriptor(async token =>
        {
            await descriptor!.LastPassOptions!.VersionOwner!.PrepareSeparately!(async () =>
            {
                preparing.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
            return default;
        })
        {
            ProjectionIdentity = CheckpointIdentity.ForVersion("rebuild", EventStreamPattern.ForPattern("test", "events"), 1)
        };
        using var worker = Worker(services, gate, clock, [Register("rebuild", descriptor), Signal("peer", peer)]);
        await worker.StartAsync(ct);
        await preparing.Task.WaitAsync(Bound, ct);

        // Act
        var completed = await Task.WhenAny(peer.Task, Task.Delay(Bound, ct));
        await worker.StopAsync(ct);

        // Assert
        Assert.Same(peer.Task, completed);
        Assert.Equal(0, gate.ObserveWorker().InFlight);
    }

    /// <summary>Two passes for a saturated projection dependency cannot exclude an independent reactor.</summary>
    [Fact]
    public async Task ShouldRunReactorGivenSaturatedProjectionStore()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var services = WorkloadLifecycleTestHost.Create();
        var gate = new WorkerAdmission(2, clock,
            dependencyCapacities: [new WorkerDependencyCapacity(WorkerAdmission.Projections, 1)]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reactor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new WorkloadLifecycleDescriptor(async token =>
        {
            _ = started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return default;
        });
        using var worker = Worker(services, gate, clock,
            [Register("first", slow), Register("second", slow), Signal("live", reactor, "reactor")]);
        await worker.StartAsync(ct);
        await started.Task.WaitAsync(Bound, ct);

        // Act
        var completed = await Task.WhenAny(reactor.Task, Task.Delay(Bound, ct));
        await worker.StopAsync(ct);

        // Assert
        Assert.Same(reactor.Task, completed);
        Assert.Equal(0, gate.ObserveWorker().InFlight);
        Assert.Equal(0, gate.ObserveWorker().Queued);
    }

    /// <summary>Waiters for dispatch count when an admitted pass checks its time slice.</summary>
    [Fact]
    public async Task ShouldYieldGivenPeerWaitingForDispatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var services = WorkloadLifecycleTestHost.Create();
        var gate = new WorkerAdmission(1, clock);
        var registry = new ProcessorRuntimeStatusRegistry();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new WorkloadLifecycleDescriptor(async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return default;
        });
        using var worker = Worker(services, gate, clock, [Register("bulk", blocked), Signal("peer", new())], registry);
        await worker.StartAsync(ct);
        await started.Task.WaitAsync(Bound, ct);
        var peer = new WorkloadIdentity("peer");
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(Bound);

        while (registry.Observe(peer) is null)
        {
            await Task.Delay(1, wait.Token);
        }

        // Act
        clock.Advance(TimeSpan.FromSeconds(5));
        var waiting = gate.ObserveWorker().Queued;
        var yielded = blocked.LastPassOptions!.ShouldYield!();
        await worker.StopAsync(ct);

        // Assert
        Assert.True(yielded);
        Assert.Equal(1, waiting);
    }

    /// <summary>Once the scope has been disposed, a delayed continuation is no longer disposing.</summary>
    [Fact]
    public async Task ShouldReportDispatchWaitGivenCompletedBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var services = WorkloadLifecycleTestHost.Create();
        var registry = new ProcessorRuntimeStatusRegistry();
        var worker = new WorkerRuntime(services.GetRequiredService<IServiceScopeFactory>(), new WorkerAdmission(1, clock),
            clock, null, null, registry, null);
        var descriptor = new WorkloadLifecycleDescriptor(_ => ValueTask.FromResult(new ProjectionPassResult(default, true)));
        var key = new WorkloadIdentity("bulk");
        var assignment = new WorkloadRunner(worker, null).Declare(Register(key.Name, descriptor))
            .Assign!(key, () => { }, new WorkloadOwnership(ct));

        // Act
        var next = await assignment.Step(false, ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        var observed = registry.Observe(key);
        await assignment.End(TimeSpan.Zero);

        // Assert
        Assert.Equal(TimeSpan.Zero, next.Delay);
        Assert.Equal("waiting_for_dispatch", observed?.Phase);
        Assert.False(observed!.HoldsPermit);
    }

    /// <summary>Reading retained events during a rebuild must use the ordinary source schema pause.</summary>
    [Fact]
    public async Task ShouldClassifyReadFailureGivenNewerSchemaDuringVersionPreparation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var identity = CheckpointIdentity.ForVersion("model", EventStreamPattern.ForPattern("test", "events"), 1);
        var newer = new NewerEventSchemaVersionException("test.data_recorded", 2, 1);
        var projector = new Rebuild(new NewerSource(newer), identity);
        var runner = new ProjectorRunner(new InMemoryEventStore());

        // Act
        var error = await Record.ExceptionAsync(() =>
            runner.RunAsync(projector, ProjectionCheckpoint.Start, ct: ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Same(newer, failure.InnerException);
        Assert.Equal(ProjectionCheckpoint.Start, failure.Checkpoint);
    }

    sealed class Rebuild(IProjectionStore store, CheckpointIdentity identity) : Projector(store, identity)
    {
        internal override ValueTask<Result> ProjectAsync(
            IReadOnlyList<DomainEventRecord> records,
            IProjectorContext context,
            CancellationToken ct
        ) => throw new InvalidOperationException();
    }

    sealed class NewerSource(Exception failure) : IProjectionStore, IVersionedProjectionStore
    {
        public bool ActivationPending => true;
        public void ValidateVersion(long? version) { }
        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            ValueTask.FromResult(ProjectionCheckpoint.Start);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
            throw new InvalidOperationException();

        public ValueTask PrepareVersionAsync(
            CheckpointIdentity identity,
            long version,
            ProjectionVersionOwner owner,
            IDomainEventReader source,
            CancellationToken ct
        ) => ValueTask.FromException(failure);

        public ValueTask ActivateVersionAsync(ProjectionCheckpoint checkpoint, bool sourceDrained, CancellationToken ct) =>
            throw new InvalidOperationException();
    }

    static WorkloadRegistration Register(string name, WorkloadLifecycleDescriptor descriptor) =>
        new(descriptor, name, WorkloadScope.Global, null);

    static WorkloadRegistration Signal(string name, TaskCompletionSource signal, string kind = "projector") =>
        Register(name, new WorkloadLifecycleDescriptor(token =>
        {
            _ = signal.TrySetResult();
            return ValueTask.FromResult(default(ProjectionPassResult));
        }, kind: kind));

    static PortiaWorkloadService Worker(
        ServiceProvider services,
        WorkerAdmission admission,
        TimeProvider clock,
        WorkloadRegistration[] processors,
        ProcessorRuntimeStatusRegistry? registry = null
    ) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), processors,
            services.GetRequiredService<IServiceProviderIsService>(), [], timeProvider: clock, processorRuntime: registry,
            workerAdmission: admission, partitionCoordinators: [new LocalShard()]);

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
