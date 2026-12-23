using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>
///     A hosted workload recovers from its checkpoint alone: it retries in fresh scopes, suspends without
///     stopping its peers, and continues after the last committed batch once a worker owns it again.
/// </summary>
public sealed class WorkloadRecoveryTests
{
    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "recovery");

    /// <summary>A terminal failure suspends its own workload, reports why, and leaves its shard peers running.</summary>
    /// <param name="transient">Whether the failure is retryable, so that it ends by spending the attempt budget.</param>
    /// <param name="attempts">The passes expected before the workload suspends.</param>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public async Task ShouldSuspendWorkloadAndKeepPeerRunningGivenTerminalFailure(bool transient, int attempts)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var failing = new WorkloadIdentity("failing");
        var failedRuns = 0;
        var peerRuns = 0;
        var failure = new ProcessorFailureException(new CheckpointIdentity(failing.Name, Source),
            ProjectionCheckpoint.Start, ProcessorFailureStage.Handling, error: RequestError.Validation("refused", transient));
        var status = new ProcessorRuntimeStatusRegistry();
        await using var provider = WorkloadLifecycleTestHost.Create();
        WorkloadRegistration[] registrations =
        [
            Register(failing.Name, token =>
            {
                token.ThrowIfCancellationRequested();
                _ = Interlocked.Increment(ref failedRuns);
                return ValueTask.FromException<ProjectionPassResult>(failure);
            }),
            Register("peer", token =>
            {
                token.ThrowIfCancellationRequested();
                _ = Interlocked.Increment(ref peerRuns);
                return ValueTask.FromResult(default(ProjectionPassResult));
            })
        ];
        using var worker = new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), registrations,
            provider.GetRequiredService<IServiceProviderIsService>(), [], processorRuntime: status,
            partitionCoordinators: [new OwnEverything()]);

        // Act
        await worker.StartAsync(ct);
        ProcessorExecutionStatus? suspended;

        try
        {
            await WaitUntilAsync(() => status.Observe(failing)?.Phase == "blocked");
            suspended = status.Observe(failing);
            var observed = Volatile.Read(ref peerRuns);
            await WaitUntilAsync(() => Volatile.Read(ref peerRuns) >= observed + 10);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.Equal(attempts, failedRuns);
        Assert.Equal(attempts, suspended?.Failures);
        Assert.Equal(nameof(ProcessorFailureStage.Handling), suspended?.Stage);
        Assert.Equal(nameof(RequestErrorKind.Validation), suspended?.Reason);
        Assert.Equal("inspect_and_restart_worker", suspended?.NextAction);
        Assert.Null(suspended?.RetryAt);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);

        static WorkloadRegistration Register(string name, Func<CancellationToken, ValueTask<ProjectionPassResult>> run) =>
            new(new WorkloadLifecycleDescriptor(run), name, WorkloadScope.Global, options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(1);
                options.MaximumFailureDelay = TimeSpan.FromMilliseconds(5);
                options.FailureAttemptLimit = 3;
            });
    }

    /// <summary>Fixing the cause and restarting the worker resumes a suspended reactor after its last committed batch.</summary>
    [Fact]
    public async Task ShouldResumeAfterLastCommittedBatchGivenWorkerRestartFollowingSuspension()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var events = new InMemoryEventStore();
        await AppendAsync(events, 1, 2, 3);
        var log = new ReactionLog { Refuse = 2 };
        await using var first = Host(client, events, log, batchSize: 1);
        var suspendedWorker = Worker(first);
        await suspendedWorker.StartAsync(ct);
        await WaitUntilAsync(() => first.GetRequiredService<ProcessorRuntimeStatusRegistry>()
            .Observe(new WorkloadIdentity("recovery"))?.Phase == "blocked");
        await suspendedWorker.StopAsync(ct);
        var beforeRestart = log.Attempts.ToArray();
        log.Refuse = null;
        await using var second = Host(client, events, log, batchSize: 1);
        var restarted = Worker(second);

        // Act
        await restarted.StartAsync(ct);

        try
        {
            await WaitUntilAsync(() => log.Attempts.Count == 4);
        }
        finally
        {
            await restarted.StopAsync(ct);
        }

        // Assert
        Assert.Equal([1, 2], beforeRestart.Select(attempt => attempt.Value));
        Assert.Equal([1, 2, 2, 3], log.Attempts.Select(attempt => attempt.Value));
        Assert.Equal(beforeRestart[1].EffectId, log.Attempts.ElementAt(2).EffectId);
        Assert.Equal(3, log.Attempts.Select(attempt => attempt.EffectId).Distinct().Count());
    }

    /// <summary>An idle reactor only reads its checkpoint, and one batch of work costs one commit.</summary>
    [Fact]
    public async Task ShouldCommitOnlyForWorkGivenIdleAndBusyHostedReactor()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var events = new InMemoryEventStore();
        var log = new ReactionLog();
        await using var provider = Host(client, events, log, batchSize: 512);
        var worker = Worker(provider);

        // Act
        await worker.StartAsync(ct);
        int writesWhileIdle;

        try
        {
            await WaitUntilAsync(() => Count(KvMode.ReadOnly) >= 5);
            writesWhileIdle = Count(KvMode.ReadWrite);
            await AppendAsync(events, 1, 2, 3, 4, 5);
            await WaitUntilAsync(() => Count(KvMode.ReadWrite) == 1);
            var observed = Count(KvMode.ReadOnly);
            await WaitUntilAsync(() => Count(KvMode.ReadOnly) >= observed + 5);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.Equal(0, writesWhileIdle);
        Assert.Equal([1, 2, 3, 4, 5], log.Attempts.Select(attempt => attempt.Value));
        var write = Assert.Single(client.Transactions, transaction => transaction.Mode == KvMode.ReadWrite);
        Assert.Equal(1, write.Commits);
        Assert.Equal(KvDurability.Sync, write.Durability);

        int Count(KvMode mode)
        {
            lock (client.Transactions)
                return client.Transactions.Count(transaction => transaction.Mode == mode);
        }
    }

    /// <summary>A hosted reactor saves the events it handled when its partition is released, and nothing once it is lost.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task ShouldSaveHandledEventsOnlyWhileOwnedGivenPartitionEndsInsideBatch(bool lost, int saves)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var events = new InMemoryEventStore();
        await AppendAsync(events, 1, 2, 3);
        using var owner = new EndingOwner(lost);
        var log = new ReactionLog { Handling = value => value == 2 ? owner.EndAsync() : Task.CompletedTask };
        await using var provider = Host(client, events, log, batchSize: 512, owner);
        var worker = Worker(provider);

        // Act
        await worker.StartAsync(ct);

        try
        {
            await owner.Ended.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.Equal([1, 2], log.Attempts.Select(attempt => attempt.Value));
        Assert.Equal(saves, client.Transactions.Count(transaction => transaction.Mode == KvMode.ReadWrite));
    }

    /// <summary>A retry uses a new scope and the progress stored when it runs, not what the failed pass loaded.</summary>
    [Fact]
    public async Task ShouldUseFreshScopeAndStoredProgressGivenRetry()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var advanced = new ProjectionCheckpoint(new EventCursor("advanced"));
        var descriptor = new ScopedDescriptor
        {
            Run = static pass => pass == 1 ? throw new IOException("reader unavailable") : null
        };
        await using var provider = ScopedHost();
        using var worker = ScopedWorker(provider, clock, new WorkloadLifecycleCoordinator(), attempts: 2, descriptor);
        await worker.StartAsync(ct);

        // Act
        try
        {
            var delay = await clock.WaitForDelayAsync(ct);
            descriptor.Stored = advanced;
            clock.Advance(delay);
            _ = await clock.WaitForDelayAsync(ct);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.Equal([ProjectionCheckpoint.Start, advanced], descriptor.Passes.Select(pass => pass.Checkpoint));
        Assert.NotSame(descriptor.Passes[0].Scope, descriptor.Passes[1].Scope);
        Assert.All(descriptor.Passes, pass => Assert.True(pass.Scope.Disposed));
    }

    /// <summary>Losing ownership during a retry delay ends the workload without another pass.</summary>
    [Fact]
    public async Task ShouldStopRetryingGivenRevocationDuringBackoff()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var descriptor = new ScopedDescriptor { Run = static _ => throw new IOException("reader unavailable") };
        await using var provider = ScopedHost();
        using var worker = ScopedWorker(provider, clock, new WorkloadLifecycleCoordinator(), attempts: 5, descriptor);
        await worker.StartAsync(ct);
        var delay = await clock.WaitForDelayAsync(ct);

        // Act
        await worker.StopAsync(ct);
        clock.Advance(delay);

        // Assert
        Assert.True(Assert.Single(descriptor.Passes).Scope.Disposed);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    /// <summary>Admission stays occupied until the pass scope finishes disposing.</summary>
    [Fact]
    public async Task ShouldHoldPermitUntilScopeDisposalFinishesGivenWaitingPeer()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new ScopedDescriptor
        {
            Dispose = async () =>
            {
                _ = disposing.TrySetResult();
                await finishDisposal.Task.WaitAsync(ct);
            }
        };
        var peer = new ScopedDescriptor();
        var coordinator = new PeerCoordinator(disposing.Task);
        await using var provider = ScopedHost();
        using var worker = ScopedWorker(provider, new ManualTestClock(), coordinator, attempts: 1, first, peer);
        await worker.StartAsync(ct);

        // Act
        int peerPassesDuringDisposal;

        try
        {
            await coordinator.PeerInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            peerPassesDuringDisposal = peer.Passes.Count;
            finishDisposal.SetResult();
            await WaitUntilAsync(() => peer.Passes.Count == 1);
        }
        finally
        {
            _ = finishDisposal.TrySetResult();
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.Equal(0, peerPassesDuringDisposal);
        Assert.True(first.Passes[0].Scope.Disposed);
    }

    /// <summary>A failed scope disposal reports the progress its completed pass had already confirmed.</summary>
    [Fact]
    public async Task ShouldReportConfirmedProgressGivenCompletedPassAndScopeDisposalFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var confirmed = new ProjectionCheckpoint(new EventCursor("confirmed"));
        var cleanup = new IOException("scope disposal failed");
        var descriptor = new ScopedDescriptor
        {
            Run = _ => new ProjectionPassResult(confirmed, false),
            Dispose = () => ValueTask.FromException(cleanup)
        };
        await using var provider = ScopedHost();
        using var worker = ScopedWorker(provider, new ManualTestClock(), new WorkloadLifecycleCoordinator(), attempts: 1, descriptor);
        await worker.StartAsync(ct);

        // Act
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(Assert.IsType<WorkloadFailureException>(error).InnerException);
        Assert.Equal(ProcessorFailureStage.Disposing, failure.Stage);
        Assert.Equal(confirmed, failure.Checkpoint);
        Assert.Same(cleanup, failure.InnerException);
    }

    /// <summary>Scope cleanup preserves the original processing exception.</summary>
    [Fact]
    public async Task ShouldRetainPrimaryFailureGivenScopeDisposalFails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var processing = new IOException("processing failed");
        var cleanup = new IOException("scope disposal failed");
        var descriptor = new ScopedDescriptor
        {
            Run = _ => throw processing,
            Dispose = () => ValueTask.FromException(cleanup)
        };
        await using var provider = ScopedHost();
        using var worker = ScopedWorker(provider, new ManualTestClock(), new WorkloadLifecycleCoordinator(), attempts: 1, descriptor);
        await worker.StartAsync(ct);

        // Act
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.Same(processing, Assert.IsType<WorkloadFailureException>(error).InnerException);
        Assert.Same(cleanup, processing.Data["Portia.CleanupException"]);
    }

    static ServiceProvider Host(
        FakeKvClient client,
        InMemoryEventStore events,
        ReactionLog log,
        int batchSize,
        IWorkloadPartitionCoordinator? coordinator = null
    )
    {
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddSingleton<IProjectionCheckpointStore>(
            new FitzKvCheckpointStore(client, "kv://test/recovery/checkpoints", KvDurability.Sync));
        _ = services.AddSingleton(coordinator ?? new OwnEverything());
        _ = services.AddSingleton(log);
        _ = services.AddPortia().AddReactor<RecoveringReactor>("recovery", Source, options =>
        {
            options.PollInterval = TimeSpan.FromMilliseconds(1);
            options.Processing = new ProjectionRunOptions { MaxBatchSize = batchSize };
        }).AddWorkers();
        return services.BuildServiceProvider();
    }

    static BackgroundService Worker(ServiceProvider provider) =>
        provider.GetServices<IHostedService>().OfType<BackgroundService>().Single();

    static async Task AppendAsync(InMemoryEventStore events, params int[] values)
    {
        var id = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("test", "recovery", id.ToString()), 0,
            values.Select((value, index) => DomainEventSeed.Attach(new ValueChanged(value), id, (ulong)index + 1)).ToArray());
    }

    static ServiceProvider ScopedHost()
    {
        var services = new ServiceCollection();
        _ = services.AddPortia();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped<PassScope>();
        return services.BuildServiceProvider();
    }

    static PortiaWorkloadService ScopedWorker(
        ServiceProvider provider,
        ManualTestClock clock,
        IWorkloadCoordinator coordinator,
        int attempts,
        ScopedDescriptor first,
        ScopedDescriptor? peer = null
    )
    {
        List<WorkloadRegistration> registrations =
            [new(first, "first", WorkloadScope.Global, options => options.FailureAttemptLimit = attempts)];

        if (peer is not null)
            registrations.Add(new WorkloadRegistration(peer, "peer", WorkloadScope.Global, null));

        return new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), registrations,
            provider.GetRequiredService<IServiceProviderIsService>(), [coordinator], timeProvider: clock,
            workerOptions: new PortiaWorkerOptions { MaxConcurrentPasses = 1 });
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        while (!condition())
            await Task.Delay(1, deadline.Token);
    }

    internal sealed class ReactionLog
    {
        internal int? Refuse { get; set; }
        internal Func<int, Task> Handling { get; init; } = static _ => Task.CompletedTask;
        internal ConcurrentQueue<(int Value, Uuid EffectId)> Attempts { get; } = new();
    }

    internal sealed class RecoveringReactor(ReactionLog log) : IReactorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            log.Attempts.Enqueue((context.Trigger.Value, context.CreateEffectId("effect")));
            await log.Handling(context.Trigger.Value);
            return context.Trigger.Value == log.Refuse
                ? Result.Failure(RequestError.Validation("refused"))
                : Result.Success;
        }
    }

    // One shard that owns every workload declared when it starts.
    sealed class OwnEverything : IWorkloadPartitionCoordinator
    {
        public TimeSpan ReconciliationInterval => TimeSpan.FromMilliseconds(5);

        public Task RunPartitionsAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<Func<WorkloadPartition>, WorkloadOwnership, Task> run,
            CancellationToken ct = default
        )
        {
            var keys = workloads().ToHashSet();
            var owned = new WorkloadPartition(keys, keys.Contains);
            return run(() => owned, new WorkloadOwnership(ct));
        }
    }

    // Owns every workload until the test ends that ownership, then runs nothing.
    sealed class EndingOwner(bool lost) : IWorkloadPartitionCoordinator, IDisposable
    {
        readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly CancellationTokenSource _lost = new();
        readonly CancellationTokenSource _released = new();

        public TimeSpan ReconciliationInterval => TimeSpan.FromMilliseconds(5);
        internal Task Ended => _ended.Task;
        internal Task EndAsync() => (lost ? _lost : _released).CancelAsync();

        public async Task RunPartitionsAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<Func<WorkloadPartition>, WorkloadOwnership, Task> run,
            CancellationToken ct = default
        )
        {
            var keys = workloads().ToHashSet();
            var owned = new WorkloadPartition(keys, keys.Contains);
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, _lost.Token, _released.Token);
            await run(() => owned, new WorkloadOwnership(stopping.Token, _lost.Token));
            _ = _ended.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        public void Dispose()
        {
            _lost.Dispose();
            _released.Dispose();
        }
    }

    sealed class PeerCoordinator(Task firstDisposing) : IWorkloadCoordinator
    {
        internal TaskCompletionSource PeerInvoked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            var first = run(workloads().Single(identity => identity.Name == "first"), ct);

            try
            {
                await firstDisposing.WaitAsync(ct);
                var peer = run(workloads().Single(identity => identity.Name == "peer"), ct);
                PeerInvoked.SetResult();
                await peer;
            }
            finally
            {
                await first;
            }
        }
    }

    sealed class PassScope : IAsyncDisposable
    {
        internal bool Disposed { get; private set; }
        internal Func<ValueTask>? BeforeDispose { get; set; }

        public async ValueTask DisposeAsync()
        {
            Disposed = true;

            if (BeforeDispose is not null)
                await BeforeDispose();
        }
    }

    sealed class ScopedDescriptor : IWorkloadDescriptor
    {
        internal Func<int, ProjectionPassResult?>? Run { get; init; }
        internal Func<ValueTask>? Dispose { get; init; }
        internal ProjectionCheckpoint Stored { get; set; }
        internal List<(PassScope Scope, ProjectionCheckpoint Checkpoint)> Passes { get; } = [];

        public Type ComponentType => typeof(ScopedDescriptor);
        public string Kind => ProcessorKinds.Projector;

        public void Bind(IServiceProvider services, WorkloadIdentity identity, string? componentName)
        {
        }

        public EventStreamPattern Pattern(IServiceProvider services) => Source;

        public void Validate(IServiceProvider services, string componentName, ProjectionRunOptions processing)
        {
        }

        public ValueTask<ProjectionCheckpoint> LoadCheckpoint(
            IServiceProvider services,
            ProjectionRunOptions options,
            CancellationToken ct
        ) => ValueTask.FromResult(Stored);

        public ValueTask<ProjectionPassResult> RunPass(
            IServiceProvider services,
            ProjectionRunOptions options,
            ProjectionCheckpoint? checkpoint,
            CancellationToken ct
        )
        {
            var scope = services.GetRequiredService<PassScope>();
            scope.BeforeDispose = Dispose;
            Passes.Add((scope, checkpoint!.Value));
            return ValueTask.FromResult(Run?.Invoke(Passes.Count) ?? new ProjectionPassResult(checkpoint.Value, false));
        }

        public void Register(IServiceCollection services)
        {
        }
    }
}
