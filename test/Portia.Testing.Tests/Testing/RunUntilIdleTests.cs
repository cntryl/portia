namespace Cntryl.Portia;

/// <summary>Checks registered processors run through their durable checkpoints until idle.</summary>
public sealed class RunUntilIdleTests
{
    /// <summary>A checkpoint ahead of the source cannot prove that a fence was reached.</summary>
    [Fact]
    public async Task ShouldNotCompleteGivenCheckpointBeyondSourceTail()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        var aggregate = Uuid.CreateVersion4();
        var pattern = EventStreamPattern.ForPattern("test", "projectors");
        await store.AppendAsync(new EventStreamAddress("test", "projectors", aggregate.ToString()), 0,
            [Committed(new ValueChanged(1), aggregate, 1)], TestContext.Current.CancellationToken);
        await using (var batch = await target.BeginAsync(new ProjectionBatchContext(
            new CheckpointIdentity("test-projector", pattern), ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await batch.CommitAsync(new ProjectionCheckpoint(store.CursorAt(pattern, 2)), TestContext.Current.CancellationToken);
        }

        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<ITestProjectionRepository>(target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();
        var fence = await provider.CaptureFenceAsync([], TestContext.Current.CancellationToken);

        // Act
        var error = await Record.ExceptionAsync(() => fence.WaitForAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var timeout = Assert.IsType<TimeoutException>(error);
        Assert.Contains("source", timeout.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A captured fence waits for the processor's committed checkpoint.</summary>
    [Fact]
    public async Task ShouldWaitForCheckpointGivenCapturedFence()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        var aggregate = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress("test", "projectors", aggregate.ToString()), 0,
            [Committed(new ValueChanged(42), aggregate, 1)], TestContext.Current.CancellationToken);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<ITestProjectionRepository>(target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();
        var fence = await provider.CaptureFenceAsync([], TestContext.Current.CancellationToken);

        // Act
        var waiting = fence.WaitForAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).AsTask();
        var completedBeforeProcessing = waiting.IsCompleted;
        _ = await provider.RunUntilIdleAsync([], new TestProcessorRunOptions(), TestContext.Current.CancellationToken);
        await waiting;

        // Assert
        Assert.False(completedBeforeProcessing);
        Assert.Equal(42, target.Projection.Value);
    }

    /// <summary>A captured workload fence completes before a later downstream event is projected.</summary>
    [Fact]
    public async Task ShouldKeepCapturedTargetGivenLaterDownstreamAppend()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        var aggregate = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", aggregate.ToString());
        await store.AppendAsync(stream, 0, [Committed(new ValueChanged(40), aggregate, 1)], ct);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        var projector = TestProcessors.CreateTestProjector(target);
        _ = services.AddSingleton<ITestProjectionRepository>(target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();
        var identity = new WorkloadIdentity("test-projector");
        var fence = await TestProcessorFence.CaptureWorkloadAsync(provider, identity, ct);
        await store.AppendAsync(stream, 1, [Committed(new ValueIncremented(2), aggregate, 2)], ct);
        _ = await new ProjectorRunner(store).RunAsync(projector, ProjectionCheckpoint.Start,
            new ProjectionRunOptions { MaxEventsPerPass = 1 }, ct);

        // Act
        await fence.WaitForAsync(TimeSpan.FromSeconds(2), ct);

        // Assert
        Assert.Equal(40, target.Projection.Value);
        var sourceTail = await store.GetTailCursorAsync(EventStreamPattern.ForPattern("test", "projectors"), ct);
        Assert.NotEqual(sourceTail, Assert.Single(target.CommittedCursors));
    }

    /// <summary>A fence timeout identifies the workload whose checkpoint did not reach the target.</summary>
    [Fact]
    public async Task ShouldReportUnreachedCheckpointGivenFenceTimeout()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        var aggregate = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress("test", "projectors", aggregate.ToString()), 0,
            [Committed(new ValueChanged(1), aggregate, 1)], TestContext.Current.CancellationToken);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<ITestProjectionRepository>(target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();
        var fence = await provider.CaptureFenceAsync([], TestContext.Current.CancellationToken);

        // Act
        var error = await Record.ExceptionAsync(() => fence.WaitForAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var timeout = Assert.IsType<TimeoutException>(error);
        Assert.Contains("test-projector", timeout.Message, StringComparison.Ordinal);
        Assert.Contains("checkpoint", timeout.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stream://test/projectors", timeout.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     The default limits bound non-settling processors, not application size: many tenants drain to
    ///     idle even when proving idleness takes more passes than one round of work.
    /// </summary>
    [Fact]
    public async Task ShouldDrainWithDefaultLimitsGivenManyTenantWorkloads()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var checkpoints = new InMemoryProjectionStore();
        var seen = new List<string>();
        var tenants = Enumerable.Range(0, 600).Select(index => new TenantId("tenant-" + index)).ToArray();
        var aggregate = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress(tenants[0].Value, "projectors", aggregate.ToString()), 0,
            [Committed(new ValueChanged(1), aggregate, 1)], TestContext.Current.CancellationToken);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<List<string>>(seen);
        _ = services.AddSingleton<IProjectionStore>(checkpoints);
        _ = services.AddPortia().AddTestProjector<TenantProjector>("tenant-projector", TenantProjector.TenantSource);
        await using var provider = services.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() =>
            provider.RunUntilIdleAsync(tenants, ct: TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Null(failure);
        Assert.Equal([tenants[0].Value], seen);
    }

    /// <summary>Tenant workloads execute only for the tenants selected by the caller.</summary>
    [Fact]
    public async Task ShouldRunOnlySelectedTenantWorkloadsGivenSelectedTenants()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var checkpoints = new InMemoryProjectionStore();
        var seen = new List<string>();

        foreach (var realm in new[] { "tenant-a", "tenant-b", "tenant-c" })
        {
            var aggregate = Uuid.CreateVersion4();
            await store.AppendAsync(new EventStreamAddress(realm, "projectors", aggregate.ToString()), 0,
                [Committed(new ValueChanged(1), aggregate, 1)], TestContext.Current.CancellationToken);
        }

        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<List<string>>(seen);
        _ = services.AddSingleton<IProjectionStore>(checkpoints);
        _ = services.AddPortia().AddTestProjector<TenantProjector>("tenant-projector", TenantProjector.TenantSource);
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await provider.RunUntilIdleAsync([new TenantId("tenant-a"), new TenantId("tenant-b")],
            new TestProcessorRunOptions(), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["tenant-a", "tenant-b"], seen);
        Assert.Equal(2, result.EventsProcessed);
    }

    /// <summary>A failed projection remains incomplete and does not advance its checkpoint.</summary>
    [Fact]
    public async Task ShouldPreserveFailureGivenRejectedProcessingResult()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var checkpoints = new InMemoryProjectionStore();
        var aggregate = Uuid.CreateVersion4();
        var pattern = EventStreamPattern.ForPattern("test", "projectors");
        await store.AppendAsync(new EventStreamAddress("test", "projectors", aggregate.ToString()), 0,
            [Committed(new ValueChanged(1), aggregate, 1)], TestContext.Current.CancellationToken);
        var expected = RequestError.Validation("participant outcome still unresolved");
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton(expected);
        _ = services.AddSingleton<IProjectionStore>(checkpoints);
        _ = services.AddPortia().AddTestProjector<RejectingProjector>("rejecting", RejectingProjector.Source);
        await using var provider = services.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() => provider.RunUntilIdleAsync([], new TestProcessorRunOptions(),
            TestContext.Current.CancellationToken).AsTask());

        // Assert
        var diagnostic = Assert.IsType<ProcessorFailureException>(failure);
        Assert.Same(expected, diagnostic.Error);
        Assert.Equal(ProjectionCheckpoint.Start,
            await checkpoints.LoadCheckpointAsync(new CheckpointIdentity("rejecting", pattern), TestContext.Current.CancellationToken));
    }

    /// <summary>A cooperative stalled processor times out without advancing its checkpoint.</summary>
    [Fact]
    public async Task ShouldReportProcessorGivenTimeout()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var checkpoints = new InMemoryProjectionStore();
        var aggregate = Uuid.CreateVersion4();
        var pattern = EventStreamPattern.ForPattern("test", "projectors");
        await store.AppendAsync(new EventStreamAddress("test", "projectors", aggregate.ToString()), 0,
            [Committed(new ValueChanged(1), aggregate, 1)], TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton(entered);
        _ = services.AddSingleton<IProjectionStore>(checkpoints);
        _ = services.AddPortia().AddTestProjector<WaitingProjector>("waiting", WaitingProjector.Source);
        await using var provider = services.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() => provider.RunUntilIdleAsync([], new TestProcessorRunOptions
        {
            Timeout = TimeSpan.FromSeconds(2)
        }, TestContext.Current.CancellationToken).AsTask());

        // Assert
        var timeout = Assert.IsType<TimeoutException>(failure);
        Assert.Contains("waiting", timeout.Message, StringComparison.Ordinal);
        Assert.True(entered.Task.IsCompletedSuccessfully);
        Assert.Equal(ProjectionCheckpoint.Start,
            await checkpoints.LoadCheckpointAsync(new CheckpointIdentity("waiting", pattern), TestContext.Current.CancellationToken));
    }

    /// <summary>A registered projector processes every event and reaches a complete idle pass.</summary>
    [Fact]
    public async Task ShouldDrainRegisteredProjectorGivenCommittedEvents()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        var aggregate = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", aggregate.ToString());
        await store.AppendAsync(stream, 0, [Committed(new ValueChanged(40), aggregate, 1),
            Committed(new ValueIncremented(2), aggregate, 2)], TestContext.Current.CancellationToken);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<ITestProjectionRepository>(target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source,
            options => options.Processing = new ProjectionRunOptions { MaxEventsPerPass = 1 });
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await provider.RunUntilIdleAsync([], new TestProcessorRunOptions(), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(42, target.Projection.Value);
        Assert.Equal(2, target.Projection.HandlerCount);
        Assert.Equal(2, result.EventsProcessed);
        Assert.Equal(await store.GetTailCursorAsync(EventStreamPattern.ForPattern("test", "projectors"), TestContext.Current.CancellationToken),
            (await target.LoadCheckpointAsync(new CheckpointIdentity("test-projector", EventStreamPattern.ForPattern("test", "projectors")),
                TestContext.Current.CancellationToken)).Cursor);
    }

    /// <summary>An event limit stops before processing the first event beyond the configured bound.</summary>
    [Fact]
    public async Task ShouldStopBeforeExtraEventGivenEventLimit()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        var aggregate = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress("test", "projectors", aggregate.ToString()), 0,
            [Committed(new ValueChanged(1), aggregate, 1), Committed(new ValueIncremented(1), aggregate, 2),
                Committed(new ValueIncremented(1), aggregate, 3)], TestContext.Current.CancellationToken);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<ITestProjectionRepository>(target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() => provider.RunUntilIdleAsync([], new TestProcessorRunOptions { MaxEvents = 2 },
            TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("test-projector", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, target.Projection.HandlerCount);
        Assert.Equal(2, target.Projection.Value);
    }

    /// <summary>Reaching the event limit is allowed when the source is actually idle.</summary>
    [Fact]
    public async Task ShouldCompleteGivenExactlyEventLimit()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        var aggregate = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress("test", "projectors", aggregate.ToString()), 0,
            [Committed(new ValueChanged(1), aggregate, 1), Committed(new ValueIncremented(1), aggregate, 2)],
            TestContext.Current.CancellationToken);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<ITestProjectionRepository>(target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await provider.RunUntilIdleAsync([], new TestProcessorRunOptions { MaxEvents = 2 },
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, result.EventsProcessed);
        Assert.Equal(2, target.Projection.HandlerCount);
    }

    /// <summary>A runner limit is reported once, not as a processor failure that wraps itself.</summary>
    [Fact]
    public async Task ShouldReportLimitUnwrappedGivenEventLimit()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var target = new RecordingProjectionTarget();
        var aggregate = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress("test", "projectors", aggregate.ToString()), 0,
            [Committed(new ValueChanged(1), aggregate, 1), Committed(new ValueIncremented(1), aggregate, 2)],
            TestContext.Current.CancellationToken);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<ITestProjectionRepository>(target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() => provider.RunUntilIdleAsync([], new TestProcessorRunOptions { MaxEvents = 1 },
            TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal("Processor 'test-projector (global)' exceeded the event limit of 1.", error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>A fence that selects no processor identity would complete without waiting, so capture rejects it.</summary>
    [Fact]
    public async Task ShouldRejectCaptureGivenNoSelectedWorkloads()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddSingleton<List<string>>([]);
        _ = services.AddSingleton<IProjectionStore>(new InMemoryProjectionStore());
        _ = services.AddPortia().AddTestProjector<TenantProjector>("tenant-projector", TenantProjector.TenantSource);
        await using var provider = services.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() => provider.CaptureFenceAsync([], TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("no processor", error.Message, StringComparison.Ordinal);
    }

    static T Committed<T>(T ev, Uuid aggregate, ulong version) where T : DomainEvent
    {
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregate, version, DateTimeOffset.UtcNow));
        return ev;
    }

    internal sealed class RejectingProjector(RequestError error, IProjectionStore? store = null) : IProjectorHandler<ValueChanged>
    {
        public IProjectionStore? Store { get; } = store;

        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "projectors");

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Failure(error));
    }

    // AddProjector activates these projectors with their store; they record into test state, so the store is optional.
    internal sealed class TenantProjector(List<string> seen, IProjectionStore? store = null) : IProjectorHandler<ValueChanged>
    {
        public IProjectionStore? Store { get; } = store;

        public static EventStreamPattern TenantSource { get; } = EventStreamPattern.ForTenant("projectors");

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            seen.Add(context.Identity.Pattern.Realm);
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class WaitingProjector(TaskCompletionSource entered, IProjectionStore? store = null) : IProjectorHandler<ValueChanged>
    {
        public IProjectionStore? Store { get; } = store;

        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "projectors");

        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Result.Success;
        }
    }
}
