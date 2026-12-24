namespace Cntryl.Portia;

/// <summary>A hosted pass reads its checkpoint once, even when hosting loaded it before the pass.</summary>
public sealed class WorkloadPassCheckpointTests
{
    /// <summary>One unrelated append can wake many projectors without opening any write batches.</summary>
    [Fact]
    public async Task ShouldAvoidTransactionsGivenManyProjectorsWithNoMatchingEvents()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueAudited("unrelated"), id, 1)], ct);
        var targets = Enumerable.Range(0, 16).Select(_ => new RecordingProjectionTarget()).ToArray();

        // Act
        var results = new List<WorkloadPass.Result>();

        for (var index = 0; index < targets.Length; index++)
        {
            await using var provider = CreateProvider(events, targets[index], $"projector-{index}");
            results.Add(await Pass(provider).RunAsync(true, ct));
        }

        // Assert
        Assert.All(results, result =>
        {
            Assert.Null(result.Failure);
            Assert.Equal(WorkloadPass.Disposition.WaitForEvents, result.Next);
            Assert.Null(result.ConfirmedCheckpoint);
        });
        Assert.Equal(0, targets.Sum(target => target.Contexts.Count));
        Assert.Equal(0, targets.Sum(target => target.CommittedCursors.Count));
    }

    /// <summary>A replacement replays only the skipped range and commits the next effect once.</summary>
    [Fact]
    public async Task ShouldResumeFromDurableCheckpointGivenRestartDuringSkippedRange()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        await using var provider = CreateProvider(events, target);
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        await events.AppendAsync(stream, 0, [
            DomainEventSeed.Attach(new ValueChanged(10), id, 1),
            DomainEventSeed.Attach(new ValueAudited("first skip"), id, 2),
            DomainEventSeed.Attach(new ValueAudited("second skip"), id, 3),
            DomainEventSeed.Attach(new ValueAudited("third skip"), id, 4),
            DomainEventSeed.Attach(new ValueIncremented(5), id, 5)
        ], ct);
        var owner = Pass(provider);
        var initial = await owner.RunAsync(true, ct);
        var skipped = await owner.RunAsync(true, ct);
        var replacement = Pass(provider);

        // Act
        var replay = await replacement.RunAsync(true, ct);
        var completed = await replacement.RunAsync(true, ct);

        // Assert
        Assert.Null(initial.Failure);
        Assert.Null(skipped.Failure);
        Assert.Null(replay.Failure);
        Assert.Null(completed.Failure);
        Assert.Equal(WorkloadPass.Disposition.Continue, skipped.Next);
        Assert.Equal(WorkloadPass.Disposition.Continue, replay.Next);
        Assert.Null(skipped.ConfirmedCheckpoint);
        Assert.Null(replay.ConfirmedCheckpoint);
        var first = await events.CursorAfterAsync(TestProjector.Source, 1);
        var last = await events.CursorAfterAsync(TestProjector.Source, 5);
        Assert.Equal([first, last], target.CommittedCursors);
        Assert.Equal(new ProjectionCheckpoint(first), target.Contexts[1].Checkpoint);
        Assert.Equal(15, target.Projection.Value);
        Assert.Equal(2, target.Projection.HandlerCount);
    }

    /// <summary>Cooperative handoff saves verified skips. Loss of ownership leaves them for replay.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldSaveOnlyWhileOwnedGivenHandoffAfterSkippedEvents(bool lost)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        await using var provider = CreateProvider(events, target, processing: new ProjectionRunOptions { MaxEventsPerPass = 1 });
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        await events.AppendAsync(stream, 0, [
            DomainEventSeed.Attach(new ValueAudited("skip"), id, 1),
            DomainEventSeed.Attach(new ValueChanged(10), id, 2)
        ], ct);
        var registration = provider.GetRequiredService<WorkloadRegistration>();
        var runtime = new WorkerRuntime(provider.GetRequiredService<IServiceScopeFactory>(),
            new WorkerAdmission(4, TimeProvider.System), TimeProvider.System, null, null, null, null);
        using var stopping = new CancellationTokenSource();
        using var ownership = new CancellationTokenSource();
        var owner = new OwnedWorkload(runtime, null, registration, new WorkloadIdentity(registration.Name),
            new WorkloadOwnership(stopping.Token, ownership.Token));
        var first = await owner.StepAsync(true, ct);
        await stopping.CancelAsync();

        if (lost)
            await ownership.CancelAsync();

        // Act
        await owner.EndAsync(null);

        // Assert
        Assert.Equal(WorkloadPassTransition.Action.Continue, first.Next);
        Assert.Equal(0, target.Projection.HandlerCount);
        var expected = lost ? EventCursor.Start : await events.CursorAfterAsync(TestProjector.Source, 1);
        Assert.Equal(expected, (await target.LoadCheckpointAsync(registration.ProjectionIdentity!, ct)).Cursor);
        Assert.Equal(lost ? 0 : 1, target.CommittedCursors.Count);
    }

    /// <summary>Empty batches across passes are bounded even when no matching event ever arrives.</summary>
    [Fact]
    public async Task ShouldCommitOnceGivenSkippedRecordLimitAcrossPasses()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        await using var provider = CreateProvider(events, target, processing: new ProjectionRunOptions
        {
            MaxBatchSize = 512,
            MaxEventsPerPass = 2_048
        });
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        await events.AppendAsync(stream, 0, [.. Enumerable.Range(1, 4_096)
            .Select(i => DomainEventSeed.Attach(new ValueAudited("skip"), id, (ulong)i))], ct);
        var owner = Pass(provider);

        // Act
        var first = await owner.RunAsync(true, ct);
        var second = await owner.RunAsync(true, ct);

        // Assert
        Assert.Null(first.Failure);
        Assert.Null(second.Failure);
        Assert.Null(first.ConfirmedCheckpoint);
        var tail = await events.GetTailCursorAsync(TestProjector.Source, ct);
        Assert.Equal(new ProjectionCheckpoint(tail), second.ConfirmedCheckpoint);
        Assert.Equal(tail, Assert.Single(target.CommittedCursors));
        Assert.Equal(0, target.Projection.HandlerCount);
    }

    /// <summary>A failed save at the skip limit must be retried even when the source stays idle.</summary>
    [Fact]
    public async Task ShouldRetrySkipLimitSaveGivenNoNewEventsAfterTransientFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var attempts = 0;
        var target = new RecordingProjectionTarget
        {
            BeforeBegin = () =>
            {
                if (++attempts == 1)
                    throw new IOException("Store unavailable");
            }
        };
        await using var provider = CreateProvider(events, target, processing: ProjectionRunOptions.Default);
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        await events.AppendAsync(stream, 0, [.. Enumerable.Range(1, 4_096)
            .Select(i => DomainEventSeed.Attach(new ValueAudited("skip"), id, (ulong)i))], ct);
        var owner = Pass(provider);
        var failed = await owner.RunAsync(true, ct);

        // Act
        var retry = await owner.RunAsync(false, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(failed.Failure);
        Assert.Equal(ProcessorFailureStage.Beginning, failure.Stage);
        Assert.Equal(ProjectionCheckpoint.Start, failure.Checkpoint);
        Assert.Equal("Store unavailable", Assert.IsType<IOException>(failure.InnerException).Message);
        Assert.Null(retry.Failure);
        Assert.Equal(WorkloadPass.Disposition.WaitForEvents, retry.Next);
        var tail = await events.GetTailCursorAsync(TestProjector.Source, ct);
        Assert.Equal(new ProjectionCheckpoint(tail), retry.ConfirmedCheckpoint);
        Assert.Equal(tail, Assert.Single(target.CommittedCursors));
        Assert.Equal(2, attempts);
        Assert.Equal(0, target.Projection.HandlerCount);
    }

    /// <summary>A stopped worker must release its admission request even if memory pressure never clears.</summary>
    [Fact]
    public async Task ShouldBoundHandoffGivenPausedAdmissionAndNoOwnershipLossToken()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        await using var provider = CreateProvider(events, target);
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueAudited("skip"), id, 1)], ct);
        var registration = provider.GetRequiredService<WorkloadRegistration>();
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(4, clock);
        var runtime = new WorkerRuntime(provider.GetRequiredService<IServiceScopeFactory>(), gate, clock, null, null, null, null);
        using var stopping = new CancellationTokenSource();
        var owner = new OwnedWorkload(runtime, null, registration, new WorkloadIdentity(registration.Name),
            new WorkloadOwnership(stopping.Token));
        var first = await owner.StepAsync(true, ct);
        gate.ObserveHostPressure(new WorkerHostPressureSample(1, 16, 512, true, false));
        await stopping.CancelAsync();

        // Act
        var end = owner.EndAsync(null).AsTask();
        clock.Advance(TimeSpan.FromSeconds(2));
        var completed = await Task.WhenAny(end, Task.Delay(TimeSpan.FromSeconds(1), ct));
        gate.ObserveHostPressure(new WorkerHostPressureSample(1, 256, 512, false, false));
        await end.WaitAsync(TimeSpan.FromSeconds(2), ct);

        // Assert
        Assert.Equal(WorkloadPassTransition.Action.WaitForEvents, first.Next);
        Assert.Same(end, completed);
        Assert.Empty(target.Contexts);
        Assert.Empty(target.CommittedCursors);
    }

    /// <summary>
    ///     Every projector that saves its skips at handoff shares one time limit. One limit each would add up
    ///     past the time a shard may take to stop, and that ends the whole worker.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldStopShardWithinOneLimitGivenManyProjectorsWaitingToSave(bool removed)
    {
        // Arrange
        const int Projectors = 8;
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var events = new InMemoryEventStore();
        await using var provider = CreateProvider(events, new RecordingProjectionTarget());
        var id = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("test", "projectors", id.ToString()), 0,
            [DomainEventSeed.Attach(new ValueAudited("skip"), id, 1)], ct);
        var registration = provider.GetRequiredService<WorkloadRegistration>();
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(Projectors, clock);
        var runtime = new WorkerRuntime(provider.GetRequiredService<IServiceScopeFactory>(), gate, clock, null, null, null, null);
        var identities = Enumerable.Range(0, Projectors).Select(index => new WorkloadIdentity($"projector-{index}")).ToHashSet();
        var membership = new WorkloadPartition([.. identities], identities.Contains);
        using var idle = new CountdownEvent(Projectors);
        using var ended = new CountdownEvent(Projectors);
        var interval = TimeSpan.FromMinutes(1);
        var limit = TimeSpan.FromSeconds(2);
        var run = new ShardDispatch(new PassGate(Projectors), clock, interval).RunAsync(() => Volatile.Read(ref membership),
            (_, _, token) =>
            {
                var owner = new OwnedWorkload(runtime, null, registration, new WorkloadIdentity(registration.Name),
                    new WorkloadOwnership(token));
                return new ShardDispatch.Assignment(async (woken, passToken) =>
                {
                    _ = await owner.StepAsync(woken, passToken);
                    _ = idle.Signal();
                    return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
                }, async () =>
                {
                    await owner.EndAsync(null);
                    _ = ended.Signal();
                });
            }, lifetime.Token);
        Assert.True(await Task.Run(() => idle.Wait(TimeSpan.FromSeconds(5), ct), ct));
        gate.ObserveHostPressure(new WorkerHostPressureSample(1, 16, 512, true, false));

        // Act
        if (removed)
        {
            Volatile.Write(ref membership, new WorkloadPartition([], static _ => false));
            clock.Advance(interval);
        }
        else
        {
            await lifetime.CancelAsync();
        }

        var limits = 0;
        _ = await Record.ExceptionAsync(async () =>
        {
            while (limits < Projectors)
            {
                if (await clock.WaitForDelayAsync(ct).WaitAsync(TimeSpan.FromSeconds(1), ct) == limit)
                    limits++;
            }
        });
        clock.Advance(limit);
        _ = await Task.Run(() => ended.Wait(TimeSpan.FromSeconds(2), ct), ct);
        var waiting = ended.CurrentCount;
        gate.ObserveHostPressure(new WorkerHostPressureSample(1, 256, 512, false, false));
        await lifetime.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.Equal(0, waiting);
    }

    static ServiceProvider CreateProvider(
        InMemoryEventStore events,
        RecordingProjectionTarget target,
        string name = TestProjector.Name,
        ProjectionRunOptions? processing = null
    )
    {
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        _ = services.AddPortia().AddTestProjector<TestProjector>(name, TestProjector.Source,
            options => options.Processing = processing ?? new ProjectionRunOptions { MaxBatchSize = 1, MaxEventsPerPass = 2 });
        return services.BuildServiceProvider();
    }

    static WorkloadPass Pass(ServiceProvider provider)
    {
        var registration = provider.GetRequiredService<WorkloadRegistration>();
        return new WorkloadPass(provider.GetRequiredService<IServiceScopeFactory>(), new WorkerAdmission(4, TimeProvider.System),
            registration, new WorkloadIdentity(registration.Name), null, null, null);
    }

    /// <summary>A projector pass given the checkpoint hosting already loaded does not load it again.</summary>
    [Fact]
    public async Task ShouldLoadProjectorCheckpointOnceGivenCheckpointSuppliedToPass()
    {
        // Arrange
        var target = new RecordingProjectionTarget();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkloadContext>()
            .Initialize(new WorkloadIdentity("test-projector"), "test-projector");
        var descriptor = (IWorkloadDescriptor)provider.GetRequiredService<ProjectorRegistration>();
        var checkpoint = await descriptor.LoadCheckpoint(scope.ServiceProvider, ProjectionRunOptions.Default,
            TestContext.Current.CancellationToken);

        // Act
        _ = await descriptor.RunPass(scope.ServiceProvider, ProjectionRunOptions.Default, checkpoint,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, target.CheckpointLoads);
    }

    /// <summary>A reactor pass given the checkpoint hosting already loaded does not load it again.</summary>
    [Fact]
    public async Task ShouldLoadReactorCheckpointOnceGivenCheckpointSuppliedToPass()
    {
        // Arrange
        var checkpoints = new CountingCheckpointStore();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddSingleton<IProjectionCheckpointStore>(checkpoints);
        _ = services.AddSingleton(new TestReactor(new RecordingAggregateRepository()));
        _ = services.AddPortia().AddReactor<TestReactor>("test-reactor", TestReactor.Source);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkloadContext>()
            .Initialize(new WorkloadIdentity("test-reactor"), "test-reactor");
        var descriptor = (IWorkloadDescriptor)provider.GetRequiredService<ReactorRegistration>();
        var checkpoint = await descriptor.LoadCheckpoint(scope.ServiceProvider, ProjectionRunOptions.Default,
            TestContext.Current.CancellationToken);

        // Act
        _ = await descriptor.RunPass(scope.ServiceProvider, ProjectionRunOptions.Default, checkpoint,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, checkpoints.Loads);
    }

    sealed class CountingCheckpointStore : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        readonly InMemoryProjectionCheckpointStore _inner = new();

        public int Loads { get; private set; }

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
        {
            Loads++;
            return _inner.LoadAsync(identity, ct);
        }

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
            _inner.SaveAsync(identity, checkpoint, ct);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        ) => ((IConditionalProjectionCheckpointStore)_inner).SaveAsync(identity, expected, checkpoint, ct);
    }
}
