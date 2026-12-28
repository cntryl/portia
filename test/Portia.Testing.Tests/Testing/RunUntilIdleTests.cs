using System.Runtime.CompilerServices;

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
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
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
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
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
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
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
        var owner = new CountingOwnerProbe();
        _ = services.AddSingleton<IProcessorOwnerProbe>(owner);
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        var runtime = new ProcessorRuntimeStatusRegistry();
        _ = services.AddSingleton(runtime);
        var live = runtime.Start(new WorkloadIdentity("test-projector"), 3, new ManualTestClock(),
            TestContext.Current.CancellationToken);
        live.Set("waiting_for_admission", "pass");
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();
        var fence = await provider.CaptureFenceAsync([], TestContext.Current.CancellationToken);

        // Act
        var error = await Record.ExceptionAsync(() => fence.WaitForAsync(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var timeout = Assert.IsType<TimeoutException>(error);
        Assert.Contains("test-projector", timeout.Message, StringComparison.Ordinal);
        Assert.Contains("checkpoint", timeout.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stream://test/projectors", timeout.Message, StringComparison.Ordinal);
        Assert.Contains("phase='waiting_for_admission'", timeout.Message, StringComparison.Ordinal);
        Assert.Contains("stage='pass'", timeout.Message, StringComparison.Ordinal);
        Assert.True(target.CheckpointLoads > 1);
        Assert.Equal(1, owner.Observations);
        Assert.Contains("owner='True'", timeout.Message, StringComparison.Ordinal);
    }

    sealed class CountingOwnerProbe : IProcessorOwnerProbe
    {
        public int Observations { get; private set; }

        public ValueTask<ProcessorOwnerStatus> ObserveAsync(WorkloadIdentity identity, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Observations++;
            return ValueTask.FromResult(new ProcessorOwnerStatus(true, DateTimeOffset.UtcNow, "test"));
        }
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
        _ = services.AddScoped<IProjectionStore>(_ => checkpoints);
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
        _ = services.AddScoped<IProjectionStore>(_ => checkpoints);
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
        _ = services.AddScoped<IProjectionStore>(_ => checkpoints);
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
        _ = services.AddScoped<IProjectionStore>(_ => checkpoints);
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
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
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

    /// <summary>A wrapped reader can fail a later pass and resume from the first committed checkpoint.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldResumeGivenFaultInjectingEventStore(bool selected)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var inner = new InMemoryEventStore();
        var store = new FailOnceAfterStartStore(inner);
        var target = new RecordingProjectionTarget();
        var id = Uuid.CreateVersion4();
        var address = new EventStreamAddress("test", "projectors", id.ToString());
        var identity = new CheckpointIdentity(TestProjector.Name, TestProjector.Source);
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddSingleton<IEventStore>(store);
            _ = builder.Services.AddScoped<ITestProjectionRepository>(_ => target);
            _ = builder.AddProjector<TestProjector, ITestProjectionRepository>(identity,
                options => options.Processing = new ProjectionRunOptions { MaxEventsPerPass = 1 });
        });
        var writer = app.Services.GetRequiredService<IDomainEventWriter>();
        await writer.AppendAsync(address, 0, [Committed(new ValueChanged(40), id, 1)], ct);
        var first = await inner.GetTailCursorAsync(identity.Pattern, ct);
        await writer.AppendAsync(address, 1, [Committed(new ValueIncremented(2), id, 2)], ct);

        async Task DrainAsync()
        {
            if (selected)
                _ = await app.RunProcessorUntilIdleAsync<TestProjector>(ct: ct);
            else
                await app.RunUntilIdleAsync([], ct);
        }

        // Act
        var error = await Record.ExceptionAsync(DrainAsync);
        var afterFailure = await target.LoadCheckpointAsync(identity, ct);
        await DrainAsync();

        // Assert
        Assert.Same(store, writer);
        Assert.Same(store, app.Services.GetRequiredService<IDomainEventReader>());
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Same(store.Error, failure.InnerException);
        Assert.Equal(first, afterFailure.Cursor);
        Assert.Equal(42, target.Projection.Value);
        Assert.Equal(2, target.Projection.HandlerCount);
        Assert.Equal(await inner.GetTailCursorAsync(identity.Pattern, ct), (await target.LoadCheckpointAsync(identity, ct)).Cursor);
    }

    sealed class FailOnceAfterStartStore(InMemoryEventStore inner) : IEventStore
    {
        int _fail = 1;

        public IOException Error { get; } = new("The source read failed once.");

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            inner.ReadAsync(stream, fromOffset, ct);

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            if (cursor != EventCursor.Start && Interlocked.Exchange(ref _fail, 0) == 1)
                throw Error;

            await foreach (var record in inner.ReadAsync(pattern, cursor, ct))
                yield return record;
        }

        public ValueTask AppendAsync(
            EventStreamAddress stream,
            ulong expectedStreamPosition,
            IReadOnlyList<DomainEvent> events,
            CancellationToken ct = default
        ) => inner.AppendAsync(stream, expectedStreamPosition, events, ct);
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
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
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
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await provider.RunUntilIdleAsync([], new TestProcessorRunOptions { MaxEvents = 2 },
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, result.EventsProcessed);
        Assert.Equal(2, target.Projection.HandlerCount);
    }

    /// <summary>Version preparation and activation can be required even when no event budget remains.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldCheckVersionedWorkloadGivenAnotherProcessorSpentTheBudget(bool versionHasWork)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var account = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("test", "projectors", "one"), 0,
            [Committed(new ValueChanged(1), account, 1)], ct);
        var candidate = new EmptyVersionedStore();
        var pattern = EventStreamPattern.ForPattern("versioned", "projectors");
        var identity = CheckpointIdentity.ForVersion("candidate", pattern, 1);

        if (versionHasWork)
        {
            var receipt = Uuid.CreateVersion4();
            await events.AppendAsync(new EventStreamAddress("versioned", "projectors", "one"), 0,
                [Committed(new ValueChanged(3), receipt, 1)], ct);
        }

        var services = new ServiceCollection();
        var first = new RecordingProjectionTarget();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddScoped<ITestProjectionRepository>(_ => first);
        _ = services.AddScoped<IEmptyVersionedPort>(_ => candidate);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source)
            .AddProjector<EmptyVersionedProjector, IEmptyVersionedPort>(identity);
        await using var provider = services.BuildServiceProvider();

        // Act
        var error = await Record.ExceptionAsync(() => provider.RunUntilIdleAsync([], new TestProcessorRunOptions { MaxEvents = 1 }, ct).AsTask());

        // Assert
        if (versionHasWork)
        {
            Assert.Contains("exceeded the event limit", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
            Assert.False(candidate.Activated);
        }
        else
        {
            Assert.Null(error);
            Assert.True(candidate.Activated);
        }
    }

    internal sealed class EmptyVersionedProjector(IEmptyVersionedPort store) : IProjectorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) => store.ApplyAsync();
    }

    internal interface IEmptyVersionedPort
    {
        ValueTask<Result> ApplyAsync();
    }

    sealed class EmptyVersionedStore : IEmptyVersionedPort, IProjectionStore, IVersionedProjectionStore
    {
        public bool Activated { get; private set; }

        public ValueTask<Result> ApplyAsync() => throw new InvalidOperationException("A source probe must not invoke the projector.");

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            ValueTask.FromResult(ProjectionCheckpoint.Start);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
            throw new InvalidOperationException("A source probe must not start a batch.");

        public void ValidateVersion(long? version)
        {
        }

        public bool ActivationPending => !Activated;

        public ValueTask PrepareVersionAsync(
            CheckpointIdentity identity,
            long version,
            ProjectionVersionOwner owner,
            IDomainEventReader source,
            CancellationToken ct
        ) => ValueTask.CompletedTask;

        public ValueTask ActivateVersionAsync(ProjectionCheckpoint checkpoint, bool sourceDrained, CancellationToken ct)
        {
            Activated = sourceDrained;
            return ValueTask.CompletedTask;
        }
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
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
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
        _ = services.AddScoped<IProjectionStore>(_ => new InMemoryProjectionStore());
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
