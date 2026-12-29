using Cntryl.Cassie;

namespace Cntryl.Portia;

/// <summary>Exercises hosted versioned projection recovery across a provider serialization conflict.</summary>
public sealed class VersionedProjectionRecoveryTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    /// <summary>The same assignment resumes at its durable checkpoint and reports the failed version operation.</summary>
    /// <param name="duringActivation">Whether the conflict arrives after the projection batch commits.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldResumeSameAssignmentGivenVersionOperationSerializationFailure(bool duringActivation)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var services = WorkloadLifecycleTestHost.Create();
        var events = new InMemoryEventStore();
        var stream = new EventStreamAddress("test", "events", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var aggregate = Uuid.CreateVersion4();
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueIncremented(7), aggregate, 1)], ct);
        var cursor = await events.GetTailCursorAsync(pattern, ct);
        var identity = CheckpointIdentity.ForVersion("balances", pattern, 1);
        var store = new VersionStore(duringActivation);
        var projector = new Rebuild(store, identity);
        var runner = new ProjectorRunner(events);
        var clock = new ManualTestClock();
        var admission = new WorkerAdmission(1, clock);
        var registry = new ProcessorRuntimeStatusRegistry();
        var logs = new CapturingLogger();
        var runtime = new WorkerRuntime(services.GetRequiredService<IServiceScopeFactory>(), admission,
            clock, logs, null, registry, null);
        WorkloadLifecycleDescriptor? descriptor = null;
        var resumedFrom = new List<ProjectionCheckpoint>();
        descriptor = new WorkloadLifecycleDescriptor(
            token => runner.RunPassAsync(projector, resumedFrom[^1], descriptor!.LastPassOptions, token),
            () => pattern, loadCheckpoint: token =>
            {
                resumedFrom.Add(store.Checkpoint);
                return store.LoadCheckpointAsync(identity, token);
            })
        {
            ProjectionIdentity = identity
        };
        var registration = new WorkloadRegistration(descriptor, identity.ComponentName, WorkloadScope.Global, options =>
        {
            options.PollInterval = TimeSpan.FromHours(1);
            options.MaximumFailureDelay = TimeSpan.FromSeconds(1);
            options.FailureAttemptLimit = 2;
        });
        var workload = new WorkloadRunner(runtime, null).Declare(registration);
        var key = new WorkloadIdentity(registration.Name);
        var membership = new WorkloadPartition([key], candidate => candidate == key);
        var dispatcher = new ShardDispatch(admission.Turns, clock, TimeSpan.FromSeconds(1));

        // Act
        var run = dispatcher.RunAsync(() => membership,
            (name, wake, ownership) => workload.Assign!(name, wake, new WorkloadOwnership(ownership)), stopping.Token);
        ProcessorExecutionStatus failure;
        ProcessorExecutionStatus pending;
        ProjectionCheckpoint checkpointAfterFailure;

        try
        {
            failure = await WaitForPhaseAsync("retry_wait");
            checkpointAfterFailure = store.Checkpoint;

            using (await admission.EnterAsync(registration.Dependencies, false, ct))
            {
                await AdvanceUntilAsync(clock, () => registry.Observe(key)?.Phase == "waiting_for_admission", ct);
                pending = registry.Observe(key)!;
            }

            _ = await WaitForPhaseAsync("idle");
        }
        finally
        {
            await stopping.CancelAsync();
            await run.WaitAsync(Bound, ct);
        }

        // Assert
        var stage = duringActivation ? "ActivatingVersion" : "PreparingVersion";
        Assert.Equal(stage, failure.Stage);
        Assert.Equal(nameof(CassieException), failure.Reason);
        Assert.Equal(1, failure.Failures);
        Assert.NotNull(failure.RetryAt);
        Assert.False(failure.HoldsPermit);
        Assert.Equal("wait_for_capacity", pending.NextAction);
        Assert.False(pending.HoldsPermit);
        Assert.Equal(1, pending.WorkerAdmission?.InFlight);
        var entry = Assert.Single(logs.Entries, static entry => entry.EventId.Id == 2001);
        Assert.Contains(stage, entry.Message, StringComparison.Ordinal);
        Assert.Contains("40001", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private provider detail", entry.Message, StringComparison.Ordinal);
        Assert.Equal(duringActivation ? new ProjectionCheckpoint(cursor) : ProjectionCheckpoint.Start, checkpointAfterFailure);
        Assert.Equal([ProjectionCheckpoint.Start, checkpointAfterFailure], resumedFrom);
        Assert.Equal(new ProjectionCheckpoint(cursor), store.Checkpoint);
        Assert.Equal(1, store.Batches);
        Assert.Equal(2, store.Owners.Count);
        Assert.Same(store.Owners[0], store.Owners[1]);
        Assert.Equal(1, store.Owners[1].Fence);
        Assert.False(store.ActivationPending);
        Assert.Equal(0, admission.ObserveWorker().InFlight);
        return;

        async Task<ProcessorExecutionStatus> WaitForPhaseAsync(string phase)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(Bound);

            while (true)
            {
                if (registry.Observe(key) is { } status && status.Phase == phase)
                    return status;

                await Task.Delay(1, deadline.Token);
            }
        }
    }

    /// <summary>A due retry blocked by its dependency lane reports a dispatch wait and keeps its failure count.</summary>
    [Fact]
    public async Task ShouldReportDependencyWaitGivenDueRetryIsParked()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var services = WorkloadLifecycleTestHost.Create();
        var clock = new ManualTestClock();
        var admission = new WorkerAdmission(4, clock,
            dependencyCapacities: [new WorkerDependencyCapacity(WorkerAdmission.Projections, 1)]);
        var registry = new ProcessorRuntimeStatusRegistry();
        var runtime = new WorkerRuntime(services.GetRequiredService<IServiceScopeFactory>(), admission,
            clock, null, null, registry, null);
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var descriptor = new WorkloadLifecycleDescriptor(_ =>
        {
            if (++attempts == 1)
                return ValueTask.FromException<ProjectionPassResult>(new IOException("Temporary failure."));

            retried.SetResult();
            return ValueTask.FromResult(default(ProjectionPassResult));
        });
        var retryDelay = TimeSpan.FromMinutes(1);
        var registration = new WorkloadRegistration(descriptor, "retrying", WorkloadScope.Global, options =>
        {
            options.PollInterval = TimeSpan.FromHours(1);
            options.MaximumFailureDelay = retryDelay;
        });
        var blocker = new WorkloadRegistration(
            new WorkloadLifecycleDescriptor(static _ => ValueTask.FromResult(default(ProjectionPassResult))),
            "blocked", WorkloadScope.Global, null);
        var key = new WorkloadIdentity(registration.Name);
        var other = new WorkloadIdentity(blocker.Name);
        var membership = new WorkloadPartition([key], candidate => candidate == key);
        var reconciled = 0;
        DispatchTurn? waiting = null;
        var runner = new WorkloadRunner(runtime, null);
        var workloads = runner.Declare(registration);
        var otherWork = runner.Declare(blocker);
        var dispatcher = new ShardDispatch(admission.Turns, clock, TimeSpan.FromSeconds(1));

        // Act
        var run = dispatcher.RunAsync(Snapshot, Assign, stopping.Token);
        ProcessorExecutionStatus? parked;

        try
        {
            await AdvanceUntilAsync(clock, () => registry.Observe(key)?.Phase == "retry_wait", ct);

            using (await admission.EnterAsync(registration.Dependencies, false, ct))
            {
                Volatile.Write(ref membership, new WorkloadPartition([key, other], candidate => candidate == key || candidate == other));
                await AdvanceUntilAsync(clock, () => Volatile.Read(ref waiting)?.Waiting == true, ct);
                clock.Advance(retryDelay);
                var due = Volatile.Read(ref reconciled);
                await AdvanceUntilAsync(clock, () => Volatile.Read(ref reconciled) >= due + 2, ct);
                parked = registry.Observe(key);
            }

            await retried.Task.WaitAsync(Bound, ct);
        }
        finally
        {
            await stopping.CancelAsync();
            await run.WaitAsync(Bound, ct);
        }

        // Assert
        Assert.NotNull(parked);
        Assert.Equal("waiting_for_dispatch", parked.Phase);
        Assert.Equal("dependency_lane", parked.Reason);
        Assert.Equal("wait_for_capacity", parked.NextAction);
        Assert.Equal(1, parked.Failures);
        Assert.Null(parked.RetryAt);
        Assert.False(parked.HoldsPermit);
        Assert.Equal(2, attempts);
        return;

        WorkloadPartition Snapshot()
        {
            _ = Interlocked.Increment(ref reconciled);
            return Volatile.Read(ref membership);
        }

        ShardDispatch.Assignment Assign(WorkloadIdentity name, Action wake, CancellationToken ownership)
        {
            var selected = name == key ? workloads : otherWork;
            var assignment = selected.Assign!(name, wake, new WorkloadOwnership(ownership));

            if (name == other)
                Volatile.Write(ref waiting, assignment.Turn);

            return assignment;
        }
    }

    static async Task AdvanceUntilAsync(ManualTestClock clock, Func<bool> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Bound);

        while (!condition())
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, deadline.Token);
        }
    }

    sealed class Rebuild(IProjectionStore store, CheckpointIdentity identity) : Projector(store, identity)
    {
        internal override ValueTask<Result> ProjectAsync(
            IReadOnlyList<DomainEventRecord> records,
            IProjectorContext context,
            CancellationToken ct
        ) => ValueTask.FromResult(Result.Success);
    }

    sealed class VersionStore(bool duringActivation) : IProjectionStore, IVersionedProjectionStore
    {
        readonly CassieException _failure = new("private provider detail", "40001");
        int _activations;

        internal ProjectionCheckpoint Checkpoint { get; private set; } = ProjectionCheckpoint.Start;
        internal int Batches { get; private set; }
        internal List<ProjectionVersionOwner> Owners { get; } = [];
        public bool ActivationPending { get; private set; } = true;

        public void ValidateVersion(long? version)
        {
        }

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            ValueTask.FromResult(Checkpoint);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
            ValueTask.FromResult<IProjectionBatch>(new Batch(this));

        public ValueTask PrepareVersionAsync(
            CheckpointIdentity identity,
            long version,
            ProjectionVersionOwner owner,
            IDomainEventReader source,
            CancellationToken ct
        )
        {
            owner.Fence ??= 1;
            Owners.Add(owner);
            return owner.PrepareSeparately!(() => !duringActivation && Owners.Count == 1
                ? ValueTask.FromException(_failure)
                : ValueTask.CompletedTask);
        }

        public ValueTask ActivateVersionAsync(ProjectionCheckpoint checkpoint, bool sourceDrained, CancellationToken ct)
        {
            if (++_activations == 1 && duringActivation)
                return ValueTask.FromException(_failure);

            ActivationPending = false;
            return ValueTask.CompletedTask;
        }

        sealed class Batch(VersionStore store) : IProjectionBatch
        {
            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                store.Checkpoint = checkpoint;
                store.Batches++;
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
