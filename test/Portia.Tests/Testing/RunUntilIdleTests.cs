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
        _ = services.AddSingleton(new TestProjector(target));
        _ = services.AddPortia().AddProjector<TestProjector>("test-projector", WorkloadScope.Global);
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
        _ = services.AddSingleton(new TestProjector(target));
        _ = services.AddPortia().AddProjector<TestProjector>("test-projector", WorkloadScope.Global);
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
        var projector = new TestProjector(target);
        _ = services.AddSingleton(projector);
        _ = services.AddPortia().AddProjector<TestProjector>("test-projector", WorkloadScope.Global);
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
        _ = services.AddSingleton(new TestProjector(target));
        _ = services.AddPortia().AddProjector<TestProjector>("test-projector", WorkloadScope.Global);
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
        _ = services.AddScoped(_ => new TenantProjector(checkpoints, seen));
        _ = services.AddPortia().AddProjector<TenantProjector>("tenant-projector", WorkloadScope.PerTenant);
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
        _ = services.AddScoped(_ => new TenantProjector(checkpoints, seen));
        _ = services.AddPortia().AddProjector<TenantProjector>("tenant-projector", WorkloadScope.PerTenant);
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
        _ = services.AddSingleton(new RejectingProjector(checkpoints, expected));
        _ = services.AddPortia().AddProjector<RejectingProjector>("rejecting", WorkloadScope.Global);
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
        _ = services.AddSingleton(new WaitingProjector(checkpoints, entered));
        _ = services.AddPortia().AddProjector<WaitingProjector>("waiting", WorkloadScope.Global);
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
        _ = services.AddSingleton(new TestProjector(target));
        _ = services.AddPortia().AddProjector<TestProjector>("test-projector", WorkloadScope.Global,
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
        _ = services.AddSingleton(new TestProjector(target));
        _ = services.AddPortia().AddProjector<TestProjector>("test-projector", WorkloadScope.Global);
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
        _ = services.AddSingleton(new TestProjector(target));
        _ = services.AddPortia().AddProjector<TestProjector>("test-projector", WorkloadScope.Global);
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
        _ = services.AddSingleton(new TestProjector(target));
        _ = services.AddPortia().AddProjector<TestProjector>("test-projector", WorkloadScope.Global);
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
        _ = services.AddScoped(_ => new TenantProjector(new InMemoryProjectionStore(), []));
        _ = services.AddPortia().AddProjector<TenantProjector>("tenant-projector", WorkloadScope.PerTenant);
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

    sealed class RejectingProjector(IProjectionStore store, RequestError error)
        : BatchProjector(store, EventStreamPattern.ForPattern("test", "projectors"), "rejecting")
    {
        protected override ValueTask<Result> ProjectBatchAsync(
            IReadOnlyList<DomainEventRecord> records,
            IProjectorContext context,
            CancellationToken ct
        ) => ValueTask.FromResult(Result.Failure(error));
    }

    sealed class TenantProjector(IProjectionStore store, List<string> seen)
        : BatchProjector(store, EventStreamPattern.ForTenant("projectors"), "tenant-projector")
    {
        protected override ValueTask<Result> ProjectBatchAsync(
            IReadOnlyList<DomainEventRecord> records,
            IProjectorContext context,
            CancellationToken ct
        )
        {
            seen.Add(context.Identity.Pattern.Realm);
            return ValueTask.FromResult(Result.Success);
        }
    }

    sealed class WaitingProjector(IProjectionStore store, TaskCompletionSource entered)
        : BatchProjector(store, EventStreamPattern.ForPattern("test", "projectors"), "waiting")
    {
        protected override async ValueTask<Result> ProjectBatchAsync(
            IReadOnlyList<DomainEventRecord> records,
            IProjectorContext context,
            CancellationToken ct
        )
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Result.Success;
        }
    }
}
