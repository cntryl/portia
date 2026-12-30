using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Proves Portia's Fitz adapters against the real broker and real .NET Fitz client rather than
///     the focused in-memory fakes used by the unit tests.
/// </summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzBrokerIntegrationTests(FitzBrokerFixture broker)
{
    readonly FitzBrokerFixture _broker = broker;

    /// <summary>Successive processor passes reuse a negotiated filter and still advance over excluded events.</summary>
    [Fact]
    public async Task ShouldReuseFilterGivenSuccessiveProcessorPages()
    {
        // Arrange
        const uint filterReferenceCapability = 7;
        const int inlineRead = 604;
        const int registerFilter = 611;
        const int referencedRead = 613;
        var ct = TestContext.Current.CancellationToken;
        await using var writer = await _broker.CreateClientAsync();
        var operations = new ConcurrentQueue<int>();
        await using var reader = new FitzClient(writer.Config with
        {
            TransportFactory = config => new RecordingTransport(
                TransportResolver.Resolve(config with { TransportFactory = null }), operations.Enqueue)
        });
        await reader.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(5)), ct);
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<ValueAudited>(1, "test.value.audited"));
        var events = new FitzEventStore(reader.Stream, serializer);
        var destination = new FitzEventStore(writer.Stream, serializer);
        var pattern = EventStreamPattern.ForPattern("portia-integration", $"filter-reference-{Uuid.CreateVersion4()}");
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString());
        var selection = new[] { typeof(ValueChanged) };
        await destination.AppendAsync(stream, 0,
        [
            DomainEventSeed.Attach(new ValueAudited("excluded"), id, 1),
            DomainEventSeed.Attach(new ValueChanged(2), id, 2)
        ], ct);
        var expectReferences = Environment.GetEnvironmentVariable("FITZ_TEST_REQUIRE_FILTER_REFERENCES") == "true"
                               || reader.CapabilityIds.Contains(filterReferenceCapability);

        // Act
        var first = await events.ReadProcessorPageAsync(pattern, EventCursor.Start, selection, 3, ct);
        await destination.AppendAsync(stream, 2, [DomainEventSeed.Attach(new ValueChanged(3), id, 3)], ct);
        var second = await events.ReadProcessorPageAsync(pattern, first!.NextCursor, selection, 2, ct);

        // Assert
        Assert.Equal(new ValueChanged(2), Assert.Single(first.Events).Event);
        Assert.Equal(2, first.Scanned);
        Assert.True(first.CaughtUp);
        Assert.Equal(new ValueChanged(3), Assert.Single(second!.Events).Event);
        Assert.Equal(1, second.Scanned);
        Assert.True(second.CaughtUp);
        Assert.Equal(await destination.GetTailCursorAsync(pattern, ct), second.NextCursor);
        var expectedReads = expectReferences ? new[] { registerFilter, referencedRead, referencedRead } : [inlineRead, inlineRead];
        Assert.Equal(expectedReads, operations.Where(operation => operation is inlineRead or registerFilter or referencedRead));
    }

    /// <summary>Replay advances past a single event larger than its requested page budget.</summary>
    [Fact]
    public async Task ShouldKeepReplayProgressGivenEventExceedsPageBudget()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<ValueAudited>(1, "test.value.audited"));
        var events = new FitzEventStore(client.Stream, serializer);
        var pattern = EventStreamPattern.ForPattern("portia-integration", $"byte-budget-{Uuid.CreateVersion4()}");
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString());
        var body = new string('x', 320 * 1024);
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueAudited(body), id, 1)], ct);
        await events.AppendAsync(stream, 1, [DomainEventSeed.Attach(new ValueChanged(7), id, 2)], ct);

        // Act
        var head = await events.ReadProcessorPageAsync(pattern, EventCursor.Start, [typeof(ValueAudited)], 8, ct);
        var tail = await events.ReadProcessorPageAsync(pattern, head!.NextCursor, [typeof(ValueAudited)], 8, ct);
        var replay = await events.ReadAsync(pattern, ct: ct).ToListAsync(ct);

        // Assert
        Assert.Equal(body.Length, Assert.IsType<ValueAudited>(Assert.Single(head.Events).Event).Reason.Length);
        Assert.Equal(1, head.Scanned);
        Assert.False(head.CaughtUp);
        Assert.Empty(tail!.Events);
        Assert.Equal(1, tail.Scanned);
        Assert.True(tail.CaughtUp);
        Assert.Equal(2, replay.Count);
        Assert.Equal(head.NextCursor, replay[0].NextCursor);
        Assert.Equal(tail.NextCursor, replay[1].NextCursor);
    }

    /// <summary>Filtering cannot hide a schema version the reader has yet to understand.</summary>
    [Fact]
    public async Task ShouldReportNewerSchemaGivenFilteredReadAndSharedExclusions()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        var reader = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueAudited>(1, "test.value.audited").Register<ValueChanged>(1, "test.value.changed")));
        var writer = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueAudited>(2, "test.value.audited")));
        var pattern = EventStreamPattern.ForPattern("portia-integration", $"unknown-schema-{Uuid.CreateVersion4()}");
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString());
        var selection = new[] { typeof(ValueAudited) };
        _ = reader.CreateProcessorFilter([typeof(ValueAudited)]);
        await writer.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueAudited("new schema"), id, 1)], ct);

        // Act
        var error = await Record.ExceptionAsync(() => reader.ReadProcessorPageAsync(pattern, EventCursor.Start, selection, 8, ct).AsTask());

        // Assert
        Assert.IsType<NewerEventSchemaVersionException>(error);
    }

    /// <summary>Full replay commits a bounded materialized batch even when its transport uses many pages.</summary>
    [Fact]
    public async Task ShouldCommitBoundedPayloadBatchesGivenFullReplayOfWideEvents()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueAudited>(1, "test.value.audited"));
        var events = new FitzEventStore(client.Stream, serializer);
        var pattern = EventStreamPattern.ForPattern("portia-integration", $"batch-budget-{Uuid.CreateVersion4()}");
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString());
        var body = new string('x', 320 * 1024);

        for (var index = 0UL; index < 4; index++)
            await events.AppendAsync(stream, index, [DomainEventSeed.Attach(new ValueAudited(body), id, index + 1)], ct);

        var target = new RecordingProjectionTarget();
        var projector = TestProcessors.Projector(new AuditedProjector(), target, pattern, "byte-bounded");
        var reaction = new AuditedReactor();
        var checkpoints = new FitzKvCheckpointStore(client.Kv, "kv://portia/state/byte-bounded-replay");
        var reactor = TestProcessors.Reactor(reaction, checkpoints, pattern, "byte-bounded");

        // Act
        var projected = await new ProjectorRunner(events).RunAsync(projector, ProjectionCheckpoint.Start, ct: ct);
        var reacted = await new ReactorRunner(events).RunAsync(reactor, ProjectionCheckpoint.Start, ct: ct);

        // Assert
        Assert.Equal(2, target.CommittedCursors.Count);
        Assert.Equal([3, 1], reaction.BatchSizes);
        Assert.Equal(projected, reacted);
        Assert.Equal(await events.GetTailCursorAsync(pattern, ct), reacted.Cursor);
    }

    internal sealed class AuditedProjector : IProjectorHandler<ValueAudited>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueAudited> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class AuditedReactor : IBatchReactorHandler<ValueAudited>
    {
        internal List<int> BatchSizes { get; } = [];

        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<ValueAudited>> contexts, CancellationToken ct)
        {
            BatchSizes.Add(contexts.Count);
            return ValueTask.FromResult(Result.Success);
        }
    }

    /// <summary>Dependency readiness includes a borrowed coordination connection only when Fitz owns fleet decisions.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldCheckBorrowedCoordinationGivenFitzIsTheFleetCoordinator(bool fitzCoordinates)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var primary = await _broker.CreateClientAsync();
        await using var coordination = new FitzClient(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")));
        var builder = Host.CreateApplicationBuilder();
        builder.Services.Configure<PortiaStartupOptions>(options => options.Timeout = TimeSpan.FromSeconds(2));
        var portia = builder.Services.AddPortia();

        if (!fitzCoordinates)
            _ = portia.UseSingleProcessWorkloads();


        _ = portia.AddFitz(primary, fitz => fitz.UseFleet(new FleetRunOptions
        {
            MembershipSelector = "lease://startup-coordination/portia-members/*"
        }).UseCoordinationClient(coordination).AddProcessorStatusReader());
        var host = builder.Build();
        await using var owned = (IAsyncDisposable)host;

        // Act
        var failure = await Record.ExceptionAsync(() => host.StartAsync(ct));
        await host.StopAsync(ct);
        await owned.DisposeAsync();
        var borrowed = coordination.State;

        // Assert
        if (fitzCoordinates)
            Assert.Contains("fitz", Assert.IsType<TimeoutException>(failure).Message, StringComparison.Ordinal);
        else
            Assert.Null(failure);

        Assert.Equal(ConnectionState.Disconnected, borrowed);
    }

    /// <summary>A permanent tenant refusal is isolated before and after explicit ownership handoff.</summary>
    [Fact]
    public async Task ShouldKeepBothWorkersHealthyGivenPermanentBootstrapRefusalAcrossHandoff()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var firstClient = await _broker.CreateClientAsync();
        await using var secondClient = await _broker.CreateClientAsync();
        var tenant = new TenantId("refused");
        var healthy = new TenantId("healthy");
        var identity = new WorkloadIdentity("reference-data", tenant);
        var fleet = new FleetRunOptions
        {
            MembershipSelector = $"lease://test/bootstrap-refusal-{Uuid.CreateVersion4()}/*",
            ShardCount = 1,
            ReconciliationInterval = TimeSpan.FromMilliseconds(100)
        };
        string[] workerIds = ["first", "second"];
        var shard = FitzWorkloadShards.Route(fleet, identity);
        var assignment = new FleetAssignmentCache();
        var ownerId = workerIds.Single(id => assignment.GetAssignments([shard], workerIds, id).Contains(shard));
        var successorId = workerIds.Single(id => id != ownerId);
        var owner = new StartupProbe();
        var successor = new StartupProbe();
        successor.Finish.TrySetResult(RequestError.Conflict("Reference data differs."));
        var ownerDirectory = new BootstrapTenantDirectory(tenant);
        var successorDirectory = new BootstrapTenantDirectory(tenant);
        var ownerLog = new BootstrapFailureLog();
        var successorLog = new BootstrapFailureLog();
        using var first = BootstrapHost.Build(identity.Name, owner, app =>
        {
            _ = app.Services.AddSingleton<ITenantDirectory>(ownerDirectory);
            _ = app.Services.AddSingleton<ILogger<PortiaWorkloadService>>(ownerLog);
            _ = app.AddFitz(firstClient, fitz => fitz.UseFleet(fleet with { WorkerId = ownerId }).DisableRequestWorkers());
        }, scope: WorkloadScope.PerTenant);
        using var second = BootstrapHost.Build(identity.Name, successor, app =>
        {
            _ = app.Services.AddSingleton<ITenantDirectory>(successorDirectory);
            _ = app.Services.AddSingleton<ILogger<PortiaWorkloadService>>(successorLog);
            _ = app.AddFitz(secondClient, fitz => fitz.UseFleet(fleet with { WorkerId = successorId }).DisableRequestWorkers());
        }, scope: WorkloadScope.PerTenant);
        var firstStopping = first.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var secondStopping = second.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        await first.StartAsync(ct);
        var owned = await owner.Started.Reader.ReadAsync(ct);
        await second.StartAsync(ct);

        // Act
        owner.Finish.TrySetResult(RequestError.Conflict("Reference data differs."));
        var firstTerminal = await Task.WhenAny(ownerLog.Failure.Task, Task.Delay(Timeout.InfiniteTimeSpan, firstStopping)).WaitAsync(ct);
        WorkloadIdentity? healthyRun = null;

        if (ReferenceEquals(firstTerminal, ownerLog.Failure.Task))
        {
            owner.Run = static _ => ValueTask.FromResult(Result.Success);
            ownerDirectory.Changes.Writer.TryWrite(new TenantLifecycleChange(TenantLifecycleChangeKind.Added, healthy));
            healthyRun = await owner.Started.Reader.ReadAsync(ct);
        }

        await first.StopAsync(ct);
        var reassigned = await successor.Started.Reader.ReadAsync(ct);
        var secondTerminal = await Task.WhenAny(successorLog.Failure.Task, Task.Delay(Timeout.InfiniteTimeSpan, secondStopping)).WaitAsync(ct);
        var stoppedBeforeShutdown = secondStopping.IsCancellationRequested;
        await second.StopAsync(ct);

        // Assert
        Assert.Equal(identity, owned);
        Assert.Same(ownerLog.Failure.Task, firstTerminal);
        Assert.Equal(new WorkloadIdentity(identity.Name, healthy), healthyRun);
        Assert.Equal(identity, reassigned);
        Assert.Same(successorLog.Failure.Task, secondTerminal);
        Assert.False(stoppedBeforeShutdown);
    }

    sealed class BootstrapTenantDirectory(TenantId initial) : ITenantDirectory
    {
        internal Channel<TenantLifecycleChange> Changes { get; } = Channel.CreateUnbounded<TenantLifecycleChange>();

        public IAsyncEnumerable<TenantId> GetActiveTenantsAsync(CancellationToken ct = default) =>
            new FixedTenantDirectory(initial).GetActiveTenantsAsync(ct);

        public IAsyncEnumerable<TenantLifecycleChange> WatchAsync(CancellationToken ct = default) =>
            Changes.Reader.ReadAllAsync(ct);
    }

    /// <summary>The fleet reassigns a bootstrap handler after cancelling its former owner.</summary>
    [Fact]
    public async Task ShouldTransferBootstrapGivenItsOwningWorkerStops()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var firstClient = await _broker.CreateClientAsync();
        await using var secondClient = await _broker.CreateClientAsync();
        var identity = new WorkloadIdentity("reference-data");
        var fleet = new FleetRunOptions
        {
            MembershipSelector = $"lease://test/bootstrap-{Uuid.CreateVersion4()}/*",
            ShardCount = 1,
            ReconciliationInterval = TimeSpan.FromMilliseconds(100)
        };
        string[] workerIds = ["first", "second"];
        var shard = FitzWorkloadShards.Route(fleet, identity);
        var assignment = new FleetAssignmentCache();
        var ownerId = workerIds.Single(id => assignment.GetAssignments([shard], workerIds, id).Contains(shard));
        var successorId = workerIds.Single(id => id != ownerId);
        var owner = new StartupProbe();
        var successor = new StartupProbe();
        successor.Finish.TrySetResult(Result.Success);
        using var first = BootstrapHost.Build(identity.Name, owner,
            app => app.AddFitz(firstClient, fitz => fitz.UseFleet(fleet with { WorkerId = ownerId }).DisableRequestWorkers()));
        using var second = BootstrapHost.Build(identity.Name, successor,
            app => app.AddFitz(secondClient, fitz => fitz.UseFleet(fleet with { WorkerId = successorId }).DisableRequestWorkers()));
        await first.StartAsync(deadline.Token);
        var firstIdentity = await owner.Started.Reader.ReadAsync(deadline.Token);
        await second.StartAsync(deadline.Token);
        var startedBeforeHandoff = successor.Started.Reader.TryPeek(out _);

        // Act
        await first.StopAsync(deadline.Token);
        var secondIdentity = await successor.Started.Reader.ReadAsync(deadline.Token);
        await second.StopAsync(deadline.Token);

        // Assert
        Assert.Equal(identity, firstIdentity);
        Assert.False(startedBeforeHandoff);
        Assert.True(owner.Cancelled.Task.IsCompletedSuccessfully);
        Assert.Equal(identity, secondIdentity);
    }

    /// <summary>Two replicas upsert one route, changed desired state replaces it, and cancellation removes it.</summary>
    [Fact]
    public async Task ShouldUpsertAndCancelScheduleGivenDeclarativeScheduleAndRealFitzBroker()
    {
        // Arrange
        await using var firstClient = await _broker.CreateClientAsync();
        await using var secondClient = await _broker.CreateClientAsync();
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var first = new FitzRequestScheduler(firstClient.Schedule, serializer);
        var second = new FitzRequestScheduler(secondClient.Schedule, serializer);

        // Act
        const string route = "schedule://test/shared/action/run";

        // Assert
        try
        {
            Assert.Equal(route, await first.EnsureAsync(new UniversalAction(1),
                new RequestScheduleSpec("0 0 * * *"), RequestRouteValues.None,
                RequestActor.CreateSystem("replica"), TestContext.Current.CancellationToken));
            Assert.Equal(route, await second.EnsureAsync(new UniversalAction(1),
                new RequestScheduleSpec("0 0 * * *"), RequestRouteValues.None,
                RequestActor.CreateSystem("replica"), TestContext.Current.CancellationToken));
            Assert.Single(await firstClient.Schedule.ListBySelectorAsync(route, TestContext.Current.CancellationToken));

            _ = await second.EnsureAsync(new UniversalAction(2), new RequestScheduleSpec("0 1 * * *"),
                RequestRouteValues.None, RequestActor.CreateSystem("replica"), TestContext.Current.CancellationToken);
            var updated = Assert.Single(await firstClient.Schedule.ListBySelectorAsync(route, TestContext.Current.CancellationToken));
            var outer = JsonSerializer.Deserialize(updated.Payload.Span,
                FitzJsonContext.Default.FitzScheduledRequestEnvelope)!;
            var envelope = serializer.DeserializeEnvelope(outer.RequestEnvelope);
            Assert.Equal(2, Assert.IsType<UniversalAction>(envelope.Request).Value);
        }
        finally
        {
            await firstClient.Schedule.CancelAsync(route, TestContext.Current.CancellationToken);
        }

        Assert.Empty(await firstClient.Schedule.ListBySelectorAsync(route, TestContext.Current.CancellationToken));
    }

    /// <summary>A queued firing preserves identity and still requires valid credentials at execution.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldAuthenticateQueueDeliveryGivenPersistedScheduleHandoff(bool expired)
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await using var client = await _broker.CreateClientAsync();
        var realm = "scheduled-" + Guid.NewGuid().ToString("N");
        var catalog = new RequestTransportCatalog([
            new(typeof(IdentifiedCommand), [RequestTransportId.Schedule, RequestTransportId.Queue],
                new RequestRouteAttribute("*", "jobs", "work", "run"), new DiscriminatorAttribute("test.identity.command"))
        ]);
        var serializer = TestJson.Serializer(typeof(IdentifiedCommand));
        var scheduler = new FitzRequestScheduler(client.Schedule, serializer, catalog);
        var request = new IdentifiedCommand(Uuid.CreateVersion4());
        var metadata = new RequestMetadata(request.CommandId, Uuid.CreateVersion4(), Uuid.CreateVersion4());
        var route = await scheduler.ScheduleAsync(request, new RequestScheduleSpec("0 0 * * *") { EnqueueOnFiring = true },
            new RequestRouteValues(realm), RequestActor.CreateSystem("scheduler"), metadata, ct);
        ReadOnlyMemory<byte> body;

        try
        {
            body = (await client.Schedule.ListBySelectorAsync(route, ct)).Single().Payload;
        }
        finally
        {
            await scheduler.CancelAsync(route, ct);
        }

        // Supply one notification from the stored bytes without waiting for the cron clock.
        var services = new ServiceCollection();
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        _ = services.AddScoped<IScheduledRequestQueueHandoff>(_ =>
            new CommandHandoff(new FitzRequestQueuePublisher(client.Queue, serializer, catalog)));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var status = new ScheduleRuntimeStatusRegistry();
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(body), serializer, route, catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, scheduleStatus: status);
        var handler = new IdentifiedCommandHandler();
        using var bus = TestRequestBus.Create(register: builder => builder.AddRequestHandler<IdentifiedCommandHandler>(),
            configure: collection => collection.AddSingleton(handler));
        var queue = new FitzRequestQueueConsumer(client.Queue, serializer, $"queue://{realm}/jobs/work", catalog, 2);
        var failures = new List<QueuedRequestFailureContext>();
        var runner = new QueueRunner(new OneQueueConsumer(queue), RequestDeliveryScopes.FixedQueue(
            bus.Bus, new TestRequestActorValidator(expired ? "queue-token" : null),
            terminalHandler: new RecordingTerminalRequest(failures)));
        var direct = new List<RequestNotification>();

        // Act
        await foreach (var item in consumer.ReadAsync(ct))
            direct.Add(item);

        var beforeExecution = status.Observe(route);
        await runner.RunAsync(ct);

        // Assert
        Assert.Empty(direct);
        Assert.Equal(1, beforeExecution!.CompletedFirings);
        Assert.Equal(beforeExecution, status.Observe(route));

        if (expired)
        {
            Assert.Equal(QueuedRequestTerminalReason.ActorValidationFailure, Assert.Single(failures).Reason);
            Assert.Empty(handler.Contexts);
        }
        else
        {
            Assert.Empty(failures);
            var context = Assert.Single(handler.Contexts);
            Assert.IsType<QueueInvocation>(context.Invocation);
            Assert.Equal(request, context.Request);
            Assert.Equal(metadata, new RequestMetadata(context.RequestId, context.CorrelationId, context.CausationId));
        }
    }

    sealed class CommandHandoff(IRequestQueuePublisher publisher) : IScheduledRequestQueueHandoff
    {
        public ValueTask EnqueueAsync(ScheduledRequestQueueDelivery delivery, CancellationToken ct) =>
            publisher.EnqueueAsync((IdentifiedCommand)delivery.Request, delivery.RouteValues, "queue-token", delivery.Metadata, ct);
    }

    /// <summary>A real persisted schedule carries the completed producer span as its future link.</summary>
    [Fact]
    public async Task ShouldPersistScheduleProducerContextGivenRealFitzBroker()
    {
        // Arrange
        using var listener = ListenToRequests(out var activities);
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var scheduler = new FitzRequestScheduler(client.Schedule, serializer);
        const string route = "schedule://test/shared/action/run";

        // Act
        string? scheduleId = null;

        // Assert
        try
        {
            scheduleId = await scheduler.ScheduleAsync(new UniversalAction(73),
                new RequestScheduleSpec("0 0 * * *"), RequestRouteValues.None,
                RequestActor.CreateSystem("telemetry-test"), TestContext.Current.CancellationToken);
            var stored = Assert.Single(await client.Schedule.ListBySelectorAsync(route, TestContext.Current.CancellationToken));
            var scheduled = JsonSerializer.Deserialize(stored.Payload.Span,
                FitzJsonContext.Default.FitzScheduledRequestEnvelope)!;
            var envelope = serializer.DeserializeEnvelope(scheduled.RequestEnvelope);
            var producer = Assert.Single(activities,
                activity => activity.OperationName == PortiaTelemetry.SendActivityName &&
                            Equals(activity.GetTagItem("portia.transport.name"), "schedule"));

            Assert.Equal(producer.Id, envelope.TraceContext?.TraceParent);
            Assert.Equal(producer.TraceStateString, envelope.TraceContext?.TraceState);
        }
        finally
        {
            if (scheduleId is not null)
            {
                await scheduler.CancelAsync(scheduleId, TestContext.Current.CancellationToken);
            }
        }
    }

    /// <summary>
    ///     Runs the public event-store conformance suite against the real broker, so FitzEventStore
    ///     is held to the same contract a third-party adapter would be — in particular that a stale
    ///     append surfaces as EventStreamConcurrencyException and writes nothing.
    /// </summary>
    [Fact]
    public async Task ShouldSatisfyEventStoreConformanceGivenRealFitzBroker()
    {
        // Arrange
        await using var client = await _broker.CreateClientAsync();
        var probe = new FitzEventStoreProbe(client);

        // Act
        var exception = await Record.ExceptionAsync(() => EventStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Null(exception);
    }

    /// <summary>Runs the distributed ownership contract against two real Fitz client sessions.</summary>
    [Fact]
    public async Task ShouldSatisfyWorkloadCoordinatorConformanceGivenRealFitzBroker() =>
        await WorkloadCoordinatorConformance.VerifyAsync(new FitzWorkloadCoordinatorProbe(_broker), TestContext.Current.CancellationToken);

    /// <summary>
    ///     Runs the public projection-store conformance suite against <see cref="FitzKvProjectionStore" />
    ///     and a real broker, so the adapter consumers actually deploy is held to the same atomicity,
    ///     stale-checkpoint, and generation-isolation contract as the in-memory fake — in particular that
    ///     two concurrent writers of one checkpoint really do conflict in Fitz KV rather than silently
    ///     letting the loser's stale commit through and replaying the projection.
    /// </summary>
    [Fact]
    public async Task ShouldSatisfyProjectionStoreConformanceGivenRealFitzKv() =>
        await ProjectionStoreConformance.VerifyAsync(new FitzKvProjectionProbe(_broker), TestContext.Current.CancellationToken);

    /// <summary>Two real Fitz checkpoint owners cannot commit the same expected cursor.</summary>
    [Fact]
    public async Task ShouldRejectStaleReactorCheckpointWriterGivenRealFitzKv()
    {
        // Arrange
        await using var firstClient = await _broker.CreateClientAsync();
        await using var secondClient = await _broker.CreateClientAsync();
        var route = "kv://portia-integration/reactor-fence/" + Uuid.CreateVersion4();
        var identity = new CheckpointIdentity("reactor-fence",
            EventStreamPattern.ForPattern("portia-integration", "reactor-fence"));
        var first = new FitzKvCheckpointStore(firstClient.Kv, route);
        var second = new FitzKvCheckpointStore(secondClient.Kv, route);
        var expected = ProjectionCheckpoint.Start;
        var firstCheckpoint = new ProjectionCheckpoint(new EventCursor("first"));
        var secondCheckpoint = new ProjectionCheckpoint(new EventCursor("second"));

        // Act
        var outcomes = await Task.WhenAll(
            CaptureAsync(() => ((IConditionalProjectionCheckpointStore)first)
                .SaveAsync(identity, expected, firstCheckpoint, TestContext.Current.CancellationToken).AsTask()),
            CaptureAsync(() => ((IConditionalProjectionCheckpointStore)second)
                .SaveAsync(identity, expected, secondCheckpoint, TestContext.Current.CancellationToken).AsTask()));

        // Assert
        Assert.Single(outcomes, exception => exception is null);
        Assert.Single(outcomes, exception => exception is ProjectionConcurrencyException);
        var committed = outcomes[0] is null ? firstCheckpoint : secondCheckpoint;
        Assert.Equal(committed, await first.LoadAsync(identity, TestContext.Current.CancellationToken));
    }

    /// <summary>A successor saves progress after its predecessor abandons an open transaction and loses its lease.</summary>
    /// <param name="disconnect">Whether the predecessor's connection also closes.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldSaveSuccessorCheckpointGivenPredecessorAbandonedTransactionAtLeaseExpiry(bool disconnect)
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        await using var predecessorClient = await _broker.CreateClientAsync();
        await using var successorClient = await _broker.CreateClientAsync();
        var realm = "checkpoint-expiry-" + Uuid.CreateVersion4();
        var route = $"kv://{realm}/portia/checkpoints";
        var shard = $"lease://{realm}/shards/0";
        var identity = new CheckpointIdentity("reactor", EventStreamPattern.ForPattern(realm, "events"));
        var predecessor = new FitzKvCheckpointStore(predecessorClient.Kv, route, KvDurability.Sync);
        IConditionalProjectionCheckpointStore successor =
            new FitzKvCheckpointStore(successorClient.Kv, route, KvDurability.Sync);
        var started = new ProjectionCheckpoint(new EventCursor("1"));
        var advanced = new ProjectionCheckpoint(new EventCursor("2"));
        await predecessor.SaveAsync(identity, started, ct);
        await using var expiring = await predecessorClient.Lease.AcquireAsync(shard, TimeSpan.FromSeconds(2), TimeSpan.Zero, ct);
        await using var abandoned = await predecessorClient.Kv.BeginAsync(
            FitzKvCheckpoints.WorkloadRoute(route, identity), ct: ct);

        // Act
        await using var owned = await successorClient.Lease.AcquireAsync(shard, TimeSpan.FromSeconds(40),
            TimeSpan.FromSeconds(6), ct);
        var blocked = await Record.ExceptionAsync(() => successor.SaveAsync(identity, started, advanced, ct).AsTask());

        if (disconnect)
            await predecessorClient.CloseAsync(ct);

        using var handoff = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handoff.CancelAfter(new FleetRunOptions { MembershipSelector = $"lease://{realm}/members/*" }.PartitionStopTimeout);

        while (await Record.ExceptionAsync(() => successor.SaveAsync(identity, started, advanced, handoff.Token).AsTask()) is { } error)
        {
            Assert.IsType<ProjectionConcurrencyException>(error);
            await Task.Delay(TimeSpan.FromMilliseconds(250), handoff.Token);
        }

        IConditionalProjectionCheckpointStore stale = disconnect
            ? new FitzKvCheckpointStore(successorClient.Kv, route, KvDurability.Sync)
            : predecessor;
        var refused = await Record.ExceptionAsync(() =>
            stale.SaveAsync(identity, started, new ProjectionCheckpoint(new EventCursor("9")), ct).AsTask());
        var committed = await ((IProjectionCheckpointStore)successor).LoadAsync(identity, ct);

        // Assert
        Assert.IsType<ProjectionConcurrencyException>(blocked);
        Assert.IsType<ProjectionConcurrencyException>(refused);
        Assert.Equal(advanced, committed);
    }

    static async Task<Exception?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    /// <summary>
    ///     A malformed checkpoint discovered after BEGIN must release Fitz's route ownership so another
    ///     client can repair it, after which the original store can immediately begin and commit again.
    /// </summary>
    [Fact]
    public async Task ShouldReleaseTransactionGivenRealFitzAndMalformedCheckpointValidation()
    {
        // Arrange
        await using var originalClient = await _broker.CreateClientAsync();
        await using var repairClient = await _broker.CreateClientAsync();
        var route = "kv://portia-integration/projection-cleanup/" + Uuid.CreateVersion4();
        var identity = new CheckpointIdentity(
            "malformed", EventStreamPattern.ForPattern("portia-integration", "projection-cleanup"));
        var key = FitzKvCheckpoints.Key(identity);
        var resource = FitzKvCheckpoints.WorkloadRoute(route, identity);

        await using (var seed = await originalClient.Kv.BeginAsync(resource, ct: TestContext.Current.CancellationToken))
        {
            await seed.PutAsync(key, new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);
            await seed.CommitAsync(KvDurability.Sync, TestContext.Current.CancellationToken);
        }

        // Act
        var store = new FitzKvValueRepository(originalClient.Kv, route, identity.ComponentName);

        // Assert
        _ = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken));

        await using (var repair = await repairClient.Kv.BeginAsync(resource, ct: TestContext.Current.CancellationToken))
        {
            await repair.PutAsync(key, FitzKvCheckpoints.Encode(EventCursor.Start), TestContext.Current.CancellationToken);
            await repair.CommitAsync(KvDurability.Sync, TestContext.Current.CancellationToken);
        }

        await using (var batch = await store.BeginAsync(
                         new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await store.StageAsync(identity, "reused", CancellationToken.None);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);
        }

        Assert.Equal("reused", await store.ReadAsync(identity, CancellationToken.None));
    }

    /// <summary>
    ///     Verifies durable reactor progress against the real broker. A reactor's checkpoint is the only
    ///     thing standing between a restart and reissuing every external effect it has already caused,
    ///     and unlike the projection store it has no conformance suite behind it — so the round trip, the
    ///     unwritten-identity default, and separation by identity are asserted directly here.
    /// </summary>
    [Fact]
    public async Task ShouldPersistReactorCheckpointsGivenRealFitzKv()
    {
        // Arrange
        await using var client = await _broker.CreateClientAsync();
        var route = "kv://portia-integration/conformance/" + Uuid.CreateVersion4();
        var store = new FitzKvCheckpointStore(client.Kv, route);
        var pattern = EventStreamPattern.ForPattern("portia-integration", "reactions");
        var live = new CheckpointIdentity("reactor", pattern);

        // Act
        var rebuild = new CheckpointIdentity("reactor", pattern, "rebuild-1");

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadAsync(live, TestContext.Current.CancellationToken));

        await store.SaveAsync(live, new ProjectionCheckpoint(new EventCursor("42")), TestContext.Current.CancellationToken);

        Assert.Equal("42", (await store.LoadAsync(live, TestContext.Current.CancellationToken)).Cursor.ToString());
        // A rebuild generation shares the route and must not inherit the live generation's progress.
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadAsync(rebuild, TestContext.Current.CancellationToken));

        await store.SaveAsync(live, new ProjectionCheckpoint(new EventCursor("43")), TestContext.Current.CancellationToken);

        Assert.Equal("43", (await store.LoadAsync(live, TestContext.Current.CancellationToken)).Cursor.ToString());
    }

    /// <summary>
    ///     Verifies against the real broker that tenants of one reactor never contend. Fitz KV allows one
    ///     read-write transaction per resource per session, and an app shares one client across every
    ///     workload — so while tenant A's checkpoint write is in flight on that client, tenant B's save
    ///     must land on a different resource instead of failing at BEGIN, the collision that crashed a
    ///     host once every tenant's reactor shared one route.
    /// </summary>
    [Fact]
    public async Task ShouldSaveReactorCheckpointGivenAnotherTenantsCheckpointInFlight()
    {
        // Arrange
        await using var client = await _broker.CreateClientAsync();
        var route = "kv://portia-integration/conformance/" + Uuid.CreateVersion4();
        var store = new FitzKvCheckpointStore(client.Kv, route);
        var tenantA = new CheckpointIdentity("reactor", EventStreamPattern.ForPattern("tenant-a", "reactions"));
        var tenantB = new CheckpointIdentity("reactor", EventStreamPattern.ForPattern("tenant-b", "reactions"));
        await using var inFlight = await client.Kv.BeginAsync(
            FitzKvCheckpoints.WorkloadRoute(route, tenantA), ct: TestContext.Current.CancellationToken);

        // Act
        await store.SaveAsync(tenantB, new ProjectionCheckpoint(new EventCursor("7")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("7", (await store.LoadAsync(tenantB, TestContext.Current.CancellationToken)).Cursor.ToString());
    }

    /// <summary>
    ///     Verifies that a Portia domain event survives an append/read round trip through Fitz.
    /// </summary>
    [Fact]
    public async Task ShouldRoundTripDomainEventGivenRealFitzBroker()
    {
        // Arrange
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed"));
        var store = new FitzEventStore(client.Stream, serializer);
        var aggregateId = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(
            "portia-integration",
            "event-store",
            aggregateId.ToString());
        var original = new ValueChanged(42);
        original.AttachMetadata(new DomainEventMetadata(
            Uuid.CreateVersion4(),
            aggregateId,
            1,
            DateTimeOffset.UtcNow));

        await store.AppendAsync(stream, 0, [original], TestContext.Current.CancellationToken);
        var events = new List<DomainEvent>();

        // Act
        await foreach (var ev in store.ReadAsync(stream, ct: TestContext.Current.CancellationToken))
            events.Add(ev.Event);

        // Assert
        var roundTripped = Assert.IsType<ValueChanged>(Assert.Single(events));
        Assert.Equal(original.Value, roundTripped.Value);
        Assert.Equal(original.Metadata, roundTripped.Metadata);
    }

    /// <summary>Generated reactor handlers receive matching events and checkpoint through unrelated source positions.</summary>
    [Fact]
    public async Task ShouldAutomaticallyFilterGivenReactorWithUnrelatedEvents()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        var streams = new ObservedFilterReads(client.Stream);
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<WidgetNamed>(1, "test.widget.named"));
        var store = new FitzEventStore(streams, serializer);
        var pattern = EventStreamPattern.ForPattern("portia-integration", $"reactor-filter-{Uuid.CreateVersion4()}");
        var checkpoints = new FitzKvCheckpointStore(client.Kv, "kv://portia/state/filtered-reactor");
        var handler = new FilteredReactor();
        var reactor = TestProcessors.Reactor(handler, checkpoints, pattern, "filtered");
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString());
        var excludedTail = DomainEventSeed.Attach(new WidgetNamed("also unrelated"), id, 3);
        var legacyWriter = new FitzEventStore(client.Stream, new UntaggedSerializer(serializer));
        await legacyWriter.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(7), id, 1)], ct);
        await store.AppendAsync(stream, 1,
        [
            DomainEventSeed.Attach(new WidgetNamed("unrelated"), id, 2),
            excludedTail
        ], ct);
        var tail = await store.GetTailCursorAsync(pattern, ct);
        var runner = new ReactorRunner(store);
        var options = new ProjectionRunOptions { MaxBatchSize = 2, MaxEventsPerPass = 2 };

        // Act
        var first = await runner.ExecutePassAsync(reactor, ProjectionCheckpoint.Start, options, ct: ct);
        var last = await runner.ExecutePassAsync(reactor, first.Checkpoint, options, ct: ct);

        // Assert
        Assert.True(first.ContinueImmediately);
        Assert.Equal(2, first.EventsProcessed);
        Assert.Equal(1, last.EventsProcessed);
        Assert.Equal(2, streams.FilteredReads);
        Assert.Equal([7], handler.Values);
        Assert.Equal(tail, last.Checkpoint.Cursor);
        var identity = new CheckpointIdentity(reactor.Name, pattern);
        Assert.Equal(last.Checkpoint, await checkpoints.LoadAsync(identity, ct));
        var evidence = await ((IReactionCheckpointSourceStore)checkpoints).ReadCheckpointSourceAsync(identity, last.Checkpoint, ct);
        Assert.Equal(new DomainEventPosition(stream, 2, excludedTail.Metadata.EventId), evidence);
    }

    /// <summary>Empty filtered pages advance the owner's scan, leaving the next write fenced by the durable checkpoint.</summary>
    [Fact]
    public async Task ShouldDeferFilteredCheckpointGivenOnlyUnrelatedEvents()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<WidgetNamed>(1, "test.widget.named"));
        var streams = new ObservedFilterReads(client.Stream);
        var events = new FitzEventStore(streams, serializer);
        var pattern = EventStreamPattern.ForPattern("portia-integration", $"skip-{Uuid.CreateVersion4()}");
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString());
        var identity = new CheckpointIdentity("filter-projection", pattern);
        var repository = new FilteredProjectionStore(client.Kv, "kv://portia/state/filter-projection", identity.ComponentName);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddScoped<IFilteredProjectionWriter>(_ => repository);
        _ = services.AddPortia().AddProjector<FilteredProjector, IFilteredProjectionWriter>(identity,
            configure: options => options.Processing = new ProjectionRunOptions { MaxBatchSize = 1 });
        await using var provider = services.BuildServiceProvider();
        var pass = new WorkloadPass(provider.GetRequiredService<IServiceScopeFactory>(), new WorkerAdmission(4, TimeProvider.System),
            provider.GetRequiredService<WorkloadRegistration>(), new WorkloadIdentity(identity.ComponentName), null, null, null);
        await events.AppendAsync(stream, 0, [
            DomainEventSeed.Attach(new WidgetNamed("first"), id, 1),
            DomainEventSeed.Attach(new WidgetNamed("second"), id, 2)
        ], ct);
        var match = DomainEventSeed.Attach(new ValueChanged(42), id, 3);

        // Act
        var skipped = await pass.RunAsync(true, ct);
        var durable = await repository.LoadCheckpointAsync(identity, ct);
        await events.AppendAsync(stream, 2, [match], ct);
        var handled = await pass.RunAsync(true, ct);

        // Assert
        Assert.Null(skipped.Failure);
        Assert.Null(handled.Failure);
        Assert.Equal(ProjectionCheckpoint.Start, durable);
        Assert.Equal(3, streams.FilteredReads);
        var last = await repository.LoadCheckpointAsync(identity, ct);
        Assert.Equal(handled.ConfirmedCheckpoint, last);
        Assert.Equal(await events.GetTailCursorAsync(pattern, ct), last.Cursor);
        var evidence = await ((IProjectionSourceStore)repository)
            .ReadCheckpointSourceAsync(new ProjectionBatchContext(identity, last), ct);
        Assert.Equal(new DomainEventPosition(stream, 2, match.Metadata.EventId), evidence);
        Assert.Equal(new byte[] { 1 }, await repository.ReadAsync(pattern.Realm, 42, ct));
    }

    /// <summary>Projectors retain source evidence when switching between filtered and full reads.</summary>
    [Fact]
    public async Task ShouldResumeFilteredProjectionGivenFullReadBetweenPasses()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<WidgetNamed>(1, "test.widget.named"));
        var streams = new ObservedFilterReads(client.Stream);
        var events = new FitzEventStore(streams, serializer);
        var pattern = EventStreamPattern.ForPattern("portia-integration", $"projection-fallback-{Uuid.CreateVersion4()}");
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString());
        const string route = "kv://portia/state/filter-projection";
        var identity = new CheckpointIdentity("filter-projection", pattern);
        var repository = new FilteredProjectionStore(client.Kv, route, identity.ComponentName);
        var projector = TestProcessors.Projector(new FilteredProjector(repository), repository, pattern, identity.ComponentName);
        var filtered = new ProjectorRunner(events);
        var unfiltered = new ProjectorRunner(new FullEventReader(events));
        var skipped = DomainEventSeed.Attach(new WidgetNamed("unrelated"), id, 1);
        await events.AppendAsync(stream, 0, [skipped], ct);

        // Act
        var first = await filtered.RunAsync(projector, ProjectionCheckpoint.Start, ct: ct);
        var sourceStore = (IProjectionSourceStore)repository;
        var evidence = await sourceStore.ReadCheckpointSourceAsync(new ProjectionBatchContext(identity, first), ct);
        var next = DomainEventSeed.Attach(new ValueChanged(22), id, 2);
        await events.AppendAsync(stream, 1, [next], ct);
        var throughFullRead = await unfiltered.RunAsync(projector, first, ct: ct);
        var fullEvidence = await sourceStore.ReadCheckpointSourceAsync(new ProjectionBatchContext(identity, throughFullRead), ct);
        await events.AppendAsync(stream, 2, [DomainEventSeed.Attach(new ValueChanged(33), id, 3)], ct);
        var last = await filtered.RunAsync(projector, throughFullRead, ct: ct);

        // Assert
        Assert.Equal(2, streams.FilteredReads);
        Assert.Equal(new DomainEventPosition(stream, 0, skipped.Metadata.EventId), evidence);
        Assert.Equal(new DomainEventPosition(stream, 1, next.Metadata.EventId), fullEvidence);
        Assert.Equal(await events.GetTailCursorAsync(pattern, ct), last.Cursor);
        Assert.Equal(last, await FitzKvCheckpoints.LoadAsync(client.Kv, FitzKvCheckpoints.ProjectionRoute(route, identity), identity, ct));
        Assert.Equal(new byte[] { 1 }, await repository.ReadAsync(pattern.Realm, 22, ct));
        Assert.Equal(new byte[] { 1 }, await repository.ReadAsync(pattern.Realm, 33, ct));
    }

    /// <summary>An idle reactor verifies the persisted source identity before accepting the tail.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectStaleSourceReceiptGivenReactorAlreadyAtTail(bool fullReplay)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<WidgetNamed>(1, "test.widget.named"));
        var events = new FitzEventStore(client.Stream, serializer);
        var pattern = EventStreamPattern.ForPattern("portia-integration", $"idle-receipt-{Uuid.CreateVersion4()}");
        var aggregate = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(pattern.Realm, pattern.Area!, aggregate.ToString());
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new WidgetNamed("replacement"), aggregate, 1)], ct);
        var identity = new CheckpointIdentity("idle-receipt", pattern);
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(pattern, ct));
        var store = new FitzKvCheckpointStore(client.Kv, "kv://portia/state/idle-receipt");
        var original = new DomainEventPosition(stream, 0, Uuid.CreateVersion4());
        await ((IReactionCheckpointSourceStore)store).SaveAsync(identity, ProjectionCheckpoint.Start, checkpoint, original, ct);
        var handler = new FilteredReactor();
        var reactor = TestProcessors.Reactor(handler, store, pattern, identity.ComponentName);

        IDomainEventReader reader = fullReplay ? new FullEventReader(events) : events;

        // Act
        var failure = await Record.ExceptionAsync(() => new ReactorRunner(reader).RunAsync(reactor, checkpoint, ct: ct).AsTask());

        // Assert
        var error = Assert.IsType<ProcessorFailureException>(failure);
        Assert.Equal(ProcessorFailureStage.Reading, error.Stage);
        Assert.Contains("source record is missing or has changed", error.InnerException?.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Values);
        Assert.Equal(checkpoint, await store.LoadAsync(identity, ct));
    }

    /// <summary>Generated handler filters reduce transferred bodies on a sparse mixed event stream.</summary>
    [Fact]
    public async Task ShouldReduceTransferredPayloadGivenSparseMixedEventHistory()
    {
        // Arrange
        const int eventCount = 100;
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<WidgetNamed>(1, "test.widget.named"));
        var pattern = EventStreamPattern.ForPattern("portia-integration", $"sparse-filter-{Uuid.CreateVersion4()}");
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString());
        var expectedValues = Enumerable.Range(0, eventCount).Where(index => index % 20 == 19).ToArray();
        var sourceEvents = Enumerable.Range(0, eventCount)
            .Select(index => index % 20 == 19
                ? (DomainEvent)new ValueChanged(index)
                : new WidgetNamed(new string('x', 256)))
            .Select((domainEvent, index) => DomainEventSeed.Attach(domainEvent, id, (ulong)index + 1))
            .ToArray();
        var writer = new FitzEventStore(client.Stream, serializer);
        await writer.AppendAsync(stream, 0, sourceEvents, ct);
        var baseline = new ObservedFilterReads(client.Stream);

        await foreach (var page in baseline.ReadAsync(pattern.ToString(), 0, StreamReadMode.Replay, ct: ct))
            _ = page;

        var observed = new ObservedFilterReads(client.Stream);
        var store = new FitzEventStore(observed, serializer);
        var checkpoints = new FitzKvCheckpointStore(client.Kv, "kv://portia/state/sparse-filter-reactor");
        var handler = new FilteredReactor();
        var reactor = TestProcessors.Reactor(handler, checkpoints, pattern, "sparse-filtered");
        var tail = await store.GetTailCursorAsync(pattern, ct);

        // Act
        var checkpoint = await new ReactorRunner(store).RunAsync(reactor, ProjectionCheckpoint.Start, ct: ct);

        // Assert
        Assert.Equal(0, baseline.FilteredReads);
        Assert.True(observed.FilteredReads > 0);
        Assert.Equal(expectedValues, handler.Values);
        Assert.Equal(tail, checkpoint.Cursor);
        Assert.True(observed.PayloadBytes < baseline.PayloadBytes / 10,
            $"Filtered reads transferred {observed.PayloadBytes:N0} event-body bytes; full replay transferred {baseline.PayloadBytes:N0}.");
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"Filtered reads transferred {observed.PayloadBytes:N0} of {baseline.PayloadBytes:N0} event-body bytes.");
    }

    /// <summary>
    ///     Verifies schema evolution against real, persisted bytes rather than an in-memory JSON
    ///     round trip: an event written by an old serializer configuration (only the old CLR type
    ///     registered) is upcast correctly when a different serializer instance — only the new type
    ///     and an upcaster registered, simulating a later deploy with the old type gone entirely —
    ///     reads that same real Fitz stream back.
    /// </summary>
    [Fact]
    public async Task ShouldUpcastEventGivenRealFitzStreamWrittenByOlderSchemaVersion()
    {
        // Arrange
        await using var client = await _broker.CreateClientAsync();
        var aggregateId = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("portia-integration", "event-store-evolution", aggregateId.ToString());

        var writerStore = new FitzEventStore(client.Stream,
            TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<WidgetNamed>(1, "WidgetNamed")));
        var original = new WidgetNamed("Sprocket");
        original.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, 1, DateTimeOffset.UtcNow));
        await writerStore.AppendAsync(stream, 0, [original], TestContext.Current.CancellationToken);

        var readerStore = new FitzEventStore(
            client.Stream,
            TestJson.DomainSerializer(
                new DomainEventTypeCatalog().Register<WidgetRenamed>(2, "WidgetNamed"),
                [new WidgetNamedToRenamedUpcaster()]));

        var events = new List<DomainEvent>();

        // Act
        await foreach (var ev in readerStore.ReadAsync(stream, ct: TestContext.Current.CancellationToken))
            events.Add(ev.Event);

        // Assert
        var widget = Assert.IsType<WidgetRenamed>(Assert.Single(events));
        Assert.Equal("Sprocket", widget.DisplayName);
    }

    /// <summary>
    ///     Verifies that a stale writer against a real Fitz stream is rejected as
    ///     <see cref="EventStreamConcurrencyException" /> — the same type
    ///     <see cref="InMemoryEventStore" /> throws for the identical situation — rather than an
    ///     unnormalized, Fitz-specific exception a caller has no stable way to catch and retry on.
    ///     Strict structured classification relies on Fitz's stale-position code. Do not reintroduce
    ///     wording matching.
    /// </summary>
    [Fact]
    public async Task ShouldThrowConcurrencyExceptionGivenAppendingWithStaleExpectedVersion()
    {
        // Arrange
        await using var client = await _broker.CreateClientAsync();
        var serializer =
            TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed"));
        var store = new FitzEventStore(client.Stream, serializer);
        var aggregateId = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("portia-integration", "event-store-conflict", aggregateId.ToString());
        var first = new ValueChanged(1);
        first.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, 1, DateTimeOffset.UtcNow));
        await store.AppendAsync(stream, 0, [first], TestContext.Current.CancellationToken);

        var stale = new ValueChanged(2);

        // Act
        stale.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, 1, DateTimeOffset.UtcNow));

        // Assert
        _ = await Assert.ThrowsAsync<EventStreamConcurrencyException>(() =>
            store.AppendAsync(stream, 0, [stale], TestContext.Current.CancellationToken).AsTask());
    }

    /// <summary>
    ///     Verifies that session admission contention from another real client is normalized before
    ///     an event-store session exists, then the stream becomes writable after that client releases
    ///     its session.
    /// </summary>
    [Fact]
    public async Task ShouldThrowConcurrencyExceptionGivenAnotherClientOwnsAppendSession()
    {
        // Arrange
        await using var blockingClient = await _broker.CreateClientAsync();
        await using var writerClient = await _broker.CreateClientAsync();
        var serializer =
            TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed"));
        var store = new FitzEventStore(writerClient.Stream, serializer);
        var aggregateId = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("portia-integration", "event-store-session-contention",
            aggregateId.ToString());
        await using var blocker = await blockingClient.Stream.BeginAsync(stream.ToString(), ct: TestContext.Current.CancellationToken);
        var blocked = new ValueChanged(1);
        blocked.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, 1,
            DateTimeOffset.UtcNow));

        // Act
        var error = await Assert.ThrowsAsync<EventStreamConcurrencyException>(() =>
            store.AppendAsync(stream, 0, [blocked], TestContext.Current.CancellationToken).AsTask());

        // Assert
        var fitz = Assert.IsType<StreamException>(error.InnerException);
        Assert.Equal(FitzErrorCodes.StreamSessionAlreadyActive, fitz.DomainCode);

        await blocker.RollbackAsync(TestContext.Current.CancellationToken);
        var accepted = new ValueChanged(2);
        accepted.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, 1,
            DateTimeOffset.UtcNow));
        await store.AppendAsync(stream, 0, [accepted], TestContext.Current.CancellationToken);
    }

    /// <summary>
    ///     Verifies that Portia's RPC sender and server exchange a typed request and result through
    ///     two real Fitz client sessions.
    /// </summary>
    [Fact]
    public async Task ShouldRoundTripRequestGivenRealFitzBroker()
    {
        // Arrange
        using var activityListener = ListenToRequests(out var activities);
        using var meterListener = ListenToDeliveries(out var deliveries);
        await using var workerClient = await _broker.CreateClientAsync();
        await using var callerClient = await _broker.CreateClientAsync();
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        using var busHost = TestRequestBus.Create();
        var server = new FitzRpcRequestServer(
            workerClient.Rpc,
            busHost.ScopeFactory);
        await using var registration = await server.RegisterAsync<RpcGetValue, int>(TestContext.Current.CancellationToken);
        var sender = new FitzRemoteRequestSender(callerClient.Rpc, serializer, serializer);

        // Act
        var result = await sender.SendAsync<RpcGetValue, int>(
            new RpcGetValue(),
            new RequestRouteValues(),
            null, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(7, result.Value);
        // The terminal response can arrive before the server records completion telemetry.
        using var telemetryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (deliveries.IsEmpty)
            await Task.Delay(10, telemetryDeadline.Token);

        AssertParentedFitzTopology(activities, "test.rpc.get-value", "rpc");
        AssertCompletedDelivery(deliveries, "test.rpc.get-value", "rpc");
    }

    /// <summary>A real queue delivery starts a linked root and records one completed reservation.</summary>
    [Fact]
    public async Task ShouldEmitLinkedQueueTopologyGivenRealFitzBroker()
    {
        // Arrange
        await using var workerClient = await _broker.CreateClientAsync();
        await using var callerClient = await _broker.CreateClientAsync();
        const string route = "queue://test/shared/action";
        await DrainQueueAsync(workerClient.Queue, route);
        using var activityListener = ListenToRequests(out var activities);
        using var meterListener = ListenToDeliveries(out var deliveries);
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var handler = new UniversalActionHandler();
        using var busHost = TestRequestBus.Create(universalActionHandler: handler);
        var consumer = new FitzRequestQueueConsumer(workerClient.Queue, serializer, route,
            TestJson.Catalog(RequestTransportId.Queue, typeof(UniversalAction)), 5,
            TimeSpan.FromMilliseconds(100));
        var runner = new QueueRunner(new OneQueueConsumer(consumer),
            RequestDeliveryScopes.FixedQueue(busHost.Bus, new TestRequestActorValidator()));
        var publisher = new FitzRequestQueuePublisher(callerClient.Queue, serializer);

        await publisher.EnqueueAsync(new UniversalAction(74), RequestRouteValues.None, "valid-token", TestContext.Current.CancellationToken);

        // Act
        await runner.RunAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains(74, handler.HandledValues);
        AssertLinkedFitzTopology(activities, "test.shared.universal-action", "queue");
        AssertCompletedDelivery(deliveries, "test.shared.universal-action", "queue");
    }

    /// <summary>A terminal queue delivery expires and becomes reservable again through Fitz.</summary>
    [Fact]
    public async Task ShouldRedeliverTerminalQueueFailureGivenFitzQueue()
    {
        // Arrange
        await using var workerClient = await _broker.CreateClientAsync();
        await using var callerClient = await _broker.CreateClientAsync();
        var routeSuffix = Guid.NewGuid().ToString("N");
        var route = $"queue://test/shared/terminal-{routeSuffix}";
        var catalog = new RequestTransportCatalog([
            new RequestTransportRegistration(typeof(UniversalAction), [RequestTransportId.Queue],
                new RequestRouteAttribute("test", "shared", $"terminal-{routeSuffix}", "run"),
                new DiscriminatorAttribute("test.shared.universal-action"))
        ]);
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var publisher = new FitzRequestQueuePublisher(callerClient.Queue, serializer, catalog);
        var handler = new UniversalActionHandler();
        using var busHost = TestRequestBus.Create(universalActionHandler: handler);
        var failures = new List<QueuedRequestFailureContext>();
        var consumer = new FitzRequestQueueConsumer(workerClient.Queue, serializer, route, catalog, 2,
            TimeSpan.FromMilliseconds(100));
        var runner = new QueueRunner(new OneQueueConsumer(consumer), RequestDeliveryScopes.FixedQueue(
            busHost.Bus, new TestRequestActorValidator("expired-token"),
            terminalHandler: new RecordingTerminalRequest(failures)));

        await publisher.EnqueueAsync(new UniversalAction(76), RequestRouteValues.None, "expired-token", TestContext.Current.CancellationToken);

        // Act
        await runner.RunAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(QueuedRequestTerminalReason.ActorValidationFailure, Assert.Single(failures).Reason);
        Assert.Empty(handler.HandledValues);
        var redelivered = Assert.Single(await workerClient.Queue.ReserveAsync(route, TimeSpan.FromSeconds(2),
            wait: TimeSpan.FromSeconds(5), ct: TestContext.Current.CancellationToken));

        try
        {
            var envelope = serializer.DeserializeEnvelope(redelivered.Body);
            Assert.Equal(new UniversalAction(76), Assert.IsType<UniversalAction>(envelope.Request));
            await redelivered.CompleteAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            await redelivered.DisposeAsync();
        }
    }

    /// <summary>A compatible worker receives the original delivery after an older worker releases it.</summary>
    [Fact]
    public async Task ShouldRedeliverSameFitzMessageGivenNewerQueuedRequest()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var oldClient = await _broker.CreateClientAsync();
        await using var upgradedClient = await _broker.CreateClientAsync();
        var route = new RequestRouteAttribute("test", "shared", $"schema-{Uuid.CreateVersion4()}", "run");
        var oldSerializer = Serializer(1);
        var upgradedSerializer = Serializer(2);
        var queue = $"queue://test/shared/{route.Resource}";
        var oldHandler = new UniversalActionHandler();
        var upgradedHandler = new UniversalActionHandler();
        using var oldHost = TestRequestBus.Create(universalActionHandler: oldHandler);
        using var upgradedHost = TestRequestBus.Create(universalActionHandler: upgradedHandler);
        var oldConsumer = new FitzRequestQueueConsumer(oldClient.Queue, oldSerializer, queue, oldSerializer.Catalog,
            visibilityTimeoutSeconds: 2, waitDuration: TimeSpan.FromMilliseconds(100));
        var upgradedConsumer = new FitzRequestQueueConsumer(upgradedClient.Queue, upgradedSerializer, queue, upgradedSerializer.Catalog,
            visibilityTimeoutSeconds: 2, waitDuration: TimeSpan.FromMilliseconds(100));
        var oldWorker = new QueueRunner(new OneQueueConsumer(oldConsumer), RequestDeliveryScopes.FixedQueue(
            oldHost.Bus, new TestRequestActorValidator(), new QueueRunnerOptions { RetryDelay = TimeSpan.Zero }));
        var metadata = RequestMetadata.Create();
        RequestMetadata? redelivered = null;
        var upgradedWorker = new QueueRunner(new OneQueueConsumer(upgradedConsumer, item => redelivered = item.Metadata),
            RequestDeliveryScopes.FixedQueue(upgradedHost.Bus, new TestRequestActorValidator()));
        var publisher = new FitzRequestQueuePublisher(upgradedClient.Queue, upgradedSerializer);
        await publisher.EnqueueWithOptionsAsync(new UniversalAction(82), RequestRouteValues.None, "valid-token", metadata,
            new RequestQueueOptions(TtlHours: 1), ct);

        // Act
        await oldWorker.RunAsync(ct);
        await upgradedWorker.RunAsync(ct);

        // Assert
        Assert.Empty(oldHandler.HandledValues);
        Assert.Equal(82, Assert.Single(upgradedHandler.HandledValues));
        Assert.Equal(metadata, redelivered);
        Assert.Empty(await upgradedClient.Queue.ReserveAsync(queue, TimeSpan.FromSeconds(2), wait: TimeSpan.Zero, ct: ct));

        JsonRequestSerializer Serializer(int version) => new([
            new RequestTransportRegistration(typeof(UniversalAction), [RequestTransportId.Queue], route,
                new DiscriminatorAttribute("test.shared.universal-action", version))
        ], TestJson.Options());
    }

    /// <summary>A real notice delivery starts a linked root and records one completed delivery.</summary>
    [Fact]
    public async Task ShouldEmitLinkedNoticeTopologyGivenRealFitzBroker()
    {
        // Arrange
        await using var workerClient = await _broker.CreateClientAsync();
        await using var callerClient = await _broker.CreateClientAsync();
        using var activityListener = ListenToRequests(out var activities);
        using var meterListener = ListenToDeliveries(out var deliveries);
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var handler = new UniversalActionHandler();
        using var busHost = TestRequestBus.Create(universalActionHandler: handler);
        var signalingNotice = new SignalingNoticeClient(workerClient.Notice);
        var consumer = new FitzNoticeRequestConsumer(signalingNotice, serializer, "notice://test/shared/action",
            TestJson.Catalog(RequestTransportId.Notice, typeof(UniversalAction)));
        var runner = new RequestNotificationRunner(new OneNotificationConsumer(consumer),
            RequestDeliveryScopes.Fixed(busHost.Bus, new TestRequestActorValidator()));
        var run = runner.RunAsync(TestContext.Current.CancellationToken);
        await signalingNotice.Ready.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await new FitzNoticeRequestSender(callerClient.Notice, serializer)
            .PublishAsync(new UniversalAction(75), RequestRouteValues.None, "valid-token", TestContext.Current.CancellationToken);

        // Act
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains(75, handler.HandledValues);
        AssertLinkedFitzTopology(activities, "test.shared.universal-action", "notice");
        AssertCompletedDelivery(deliveries, "test.shared.universal-action", "notice");
    }

    /// <summary>
    ///     Verifies that calling a route with no registered worker fails fast and clearly, rather
    ///     than hanging — confirming, against a real broker, that <see cref="FitzRemoteRequestSender" />
    ///     deliberately imposing no timeout of its own (see its own remarks) is a safe choice: Fitz
    ///     itself already fails a call to an unregistered route in milliseconds, not by hanging until
    ///     some caller-supplied deadline.
    /// </summary>
    [Fact]
    public async Task ShouldFailFastGivenNoWorkerIsRegisteredForRoute()
    {
        // Arrange
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.Serializer(typeof(NoWorkerRegisteredPing));
        var sender = new FitzRemoteRequestSender(client.Rpc, serializer, serializer);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        var elapsed = Stopwatch.StartNew();

        // Assert
        _ = await Assert.ThrowsAnyAsync<Exception>(() =>
            sender.SendAsync(new NoWorkerRegisteredPing(), new RequestRouteValues(), null, cts.Token).AsTask());

        // Not just "it eventually throws before the 10s cap" — genuinely fast, proving this
        // isn't relying on the test's own cancellation to end the call.
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2),
            $"Took {elapsed.Elapsed} — too close to looking like a hang.");
    }

    static ActivityListener ListenToRequests(out ConcurrentBag<Activity> activities)
    {
        var captured = new ConcurrentBag<Activity>();
        activities = captured;
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PortiaTelemetry.SourceName,
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Add
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    static MeterListener ListenToDeliveries(out ConcurrentBag<DeliveryMeasurement> deliveries)
    {
        var captured = new ConcurrentBag<DeliveryMeasurement>();
        deliveries = captured;
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName &&
                    instrument.Name == "portia.request.delivery.count")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            captured.Add(new DeliveryMeasurement(value, tags.ToArray())));
        listener.Start();
        return listener;
    }

    static void AssertParentedFitzTopology(IEnumerable<Activity> captured, string requestName, string transport)
    {
        var activities = captured.Where(activity =>
            Equals(activity.GetTagItem("portia.request.name"), requestName)).ToArray();
        var send = Assert.Single(activities, activity => activity.OperationName == PortiaTelemetry.SendActivityName);
        var process = Assert.Single(activities,
            activity => activity.OperationName == PortiaTelemetry.ProcessActivityName);
        var execute = Assert.Single(activities,
            activity => activity.OperationName == PortiaTelemetry.ExecuteActivityName);
        Assert.Equal(send.TraceId, process.TraceId);
        Assert.Equal(send.SpanId, process.ParentSpanId);
        Assert.Equal(process.TraceId, execute.TraceId);
        Assert.Equal(process.SpanId, execute.ParentSpanId);
        AssertBoundedFitzTags(send, process, execute, transport);
    }

    static void AssertLinkedFitzTopology(IEnumerable<Activity> captured, string requestName, string transport)
    {
        var activities = captured.Where(activity =>
            Equals(activity.GetTagItem("portia.request.name"), requestName)).ToArray();
        var send = Assert.Single(activities, activity => activity.OperationName == PortiaTelemetry.SendActivityName);
        var process = Assert.Single(activities,
            activity => activity.OperationName == PortiaTelemetry.ProcessActivityName);
        var execute = Assert.Single(activities,
            activity => activity.OperationName == PortiaTelemetry.ExecuteActivityName);
        Assert.NotEqual(send.TraceId, process.TraceId);
        var link = Assert.Single(process.Links);
        Assert.Equal(send.TraceId, link.Context.TraceId);
        Assert.Equal(send.SpanId, link.Context.SpanId);
        Assert.Equal(process.TraceId, execute.TraceId);
        Assert.Equal(process.SpanId, execute.ParentSpanId);
        AssertBoundedFitzTags(send, process, execute, transport);
    }

    static void AssertBoundedFitzTags(Activity send, Activity process, Activity execute, string transport)
    {
        Assert.Equal(ActivityKind.Producer, send.Kind);
        Assert.Equal(ActivityKind.Consumer, process.Kind);
        Assert.Equal(ActivityKind.Internal, execute.Kind);
        Assert.Equal(
            [
                "portia.request.name", "portia.transport.name", "messaging.system", "messaging.operation.type",
                "portia.outcome"
            ],
            send.TagObjects.Select(tag => tag.Key));
        Assert.Equal(
            [
                "portia.request.name", "portia.transport.name", "messaging.system", "messaging.operation.type",
                "portia.outcome"
            ],
            process.TagObjects.Select(tag => tag.Key));
        Assert.Equal(["portia.request.name", "portia.transport.name", "portia.outcome"],
            execute.TagObjects.Select(tag => tag.Key));
        Assert.All(new[] { send, process, execute }, activity =>
        {
            Assert.Equal(transport, activity.GetTagItem("portia.transport.name"));
            Assert.Equal("success", activity.GetTagItem("portia.outcome"));
            Assert.DoesNotContain(activity.TagObjects, tag =>
                tag.Value is string value && value.Contains("://", StringComparison.Ordinal));
        });
    }

    static void AssertCompletedDelivery(
        IEnumerable<DeliveryMeasurement> captured,
        string requestName,
        string transport
    )
    {
        var delivery = Assert.Single(captured);
        Assert.Equal(1, delivery.Value);
        Assert.Equal(["portia.request.name", "portia.transport.name", "portia.outcome"],
            delivery.Tags.Select(tag => tag.Key));
        Assert.Equal([requestName, transport, "completed"], delivery.Tags.Select(tag => tag.Value));
    }

    static async Task DrainQueueAsync(IQueueClient queue, string route)
    {
        while (true)
        {
            var items = await queue.ReserveAsync(route, TimeSpan.FromSeconds(1), wait: TimeSpan.Zero);

            if (items.Length == 0)
            {
                return;
            }


            foreach (var item in items)
            {
                await item.CompleteAsync();
            }
        }
    }

    readonly record struct DeliveryMeasurement(long Value, KeyValuePair<string, object?>[] Tags);

    sealed class OneQueueConsumer(IRequestQueueConsumer inner, Action<IQueuedRequest>? observe = null) : IRequestQueueConsumer
    {
        public async IAsyncEnumerable<IQueuedRequest> ReadAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var item in inner.ReadAsync(ct).WithCancellation(ct))
            {
                observe?.Invoke(item);
                yield return item;
                yield break;
            }
        }
    }

    sealed class OneNotificationConsumer(IRequestNotificationConsumer inner) : IRequestNotificationConsumer
    {
        public async IAsyncEnumerable<RequestNotification> ReadAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var item in inner.ReadAsync(ct).WithCancellation(ct))
            {
                yield return item;
                yield break;
            }
        }
    }

    sealed class SignalingNoticeClient(INoticeClient inner) : INoticeClient
    {
        readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Ready => _ready.Task;

        public Task UnsubscribeAllAsync(CancellationToken ct = default) => inner.UnsubscribeAllAsync(ct);

        public Task PublishAsync(string route, ReadOnlyMemory<byte> body, CancellationToken ct = default) =>
            inner.PublishAsync(route, body, ct);

        public Task PublishWithAckAsync(string route, ReadOnlyMemory<byte> body, CancellationToken ct = default) =>
            inner.PublishWithAckAsync(route, body, ct);

        public async Task<NoticeSubscription> SubscribeAsync(string selector, CancellationToken ct = default)
        {
            var subscription = await inner.SubscribeAsync(selector, ct).ConfigureAwait(false);
            _ready.TrySetResult();
            return subscription;
        }
    }

    internal sealed class FilteredReactor : IReactorHandler<ValueChanged>
    {
        public List<int> Values { get; } = [];

        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            Values.Add(context.Trigger.Value);
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal interface IFilteredProjectionWriter
    {
        ValueTask WriteAsync(int value, CancellationToken ct);
    }

    internal sealed class FilteredProjectionStore(IKvClient client, string route, string component)
        : FitzKvProjectionStore(client, route, component), IFilteredProjectionWriter
    {
        public ValueTask WriteAsync(int value, CancellationToken ct) =>
            WriteBatchValueAsync(BitConverter.GetBytes(value), new byte[] { 1 }, ct);

        public async ValueTask<byte[]?> ReadAsync(string realm, int value, CancellationToken ct) =>
            (await ReadValueAsync(new TenantId(realm), BitConverter.GetBytes(value), ct))?.ToArray();
    }

    internal sealed class FilteredProjector(IFilteredProjectionWriter store) : IProjectorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            await store.WriteAsync(context.Trigger.Value, ct);
            return Result.Success;
        }
    }

    sealed class FullEventReader(IDomainEventReader inner) : IDomainEventReader
    {
        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            inner.ReadAsync(stream, fromOffset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            inner.ReadAsync(pattern, cursor, ct);

        public ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct) =>
            inner.ReadRecordAsync(stream, offset, ct);
    }

    sealed class UntaggedSerializer(IDomainEventSerializer inner) : IDomainEventSerializer
    {
        public ReadOnlyMemory<byte> Serialize(DomainEvent ev) => inner.Serialize(ev);

        public DomainEvent Deserialize(ReadOnlyMemory<byte> bytes) => inner.Deserialize(bytes);
    }

    sealed class ObservedFilterReads(IStreamClient inner) : IStreamClient
    {
        public int FilteredReads { get; private set; }
        public int PayloadBytes { get; private set; }

        public async IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            if (options?.Filter is not null)
                FilteredReads++;

            await foreach (var page in inner.ReadAsync(route, startOffset, mode, options, ct))
            {
                PayloadBytes += page.Records.Sum(record => record.Body.Length);
                yield return page;
            }
        }

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            inner.MetadataAsync(route, ct);

        public Task<IStreamSession> BeginAsync(string route, ReadOnlyMemory<byte>? ingestMetadata = null, CancellationToken ct = default) =>
            inner.BeginAsync(route, ingestMetadata, ct);

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) => inner.PeekAsync(route, ct);

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            inner.SubscribeAsync(pattern, ct);
    }

    sealed class FitzEventStoreProbe(FitzClient client) : IEventStoreConformanceProbe
    {
        public string Realm => "portia-integration";

        /// <summary>A fresh area per run, so isolation needs no destructive broker operation.</summary>
        public string Area { get; } = "conformance-" + Uuid.CreateVersion4();

        public ValueTask ResetAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask<IEventStore> OpenAsync(CancellationToken ct = default) => ValueTask.FromResult<IEventStore>(
            new FitzEventStore(client.Stream, TestJson.DomainSerializer(
                new DomainEventTypeCatalog().Register<ConformanceEvent>(1, "portia.conformance.event"))));
    }

    sealed class FitzWorkloadCoordinatorProbe(FitzBrokerFixture broker)
        : IWorkloadCoordinatorConformanceProbe
    {
        string _membershipSelector = string.Empty;

        public TimeSpan ConvergenceTimeout => TimeSpan.FromSeconds(10);

        public TimeSpan StabilityWindow => TimeSpan.FromMilliseconds(500);

        public ValueTask ResetAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _membershipSelector = $"lease://portia-integration/conformance-{Uuid.CreateVersion4()}/*";
            return ValueTask.CompletedTask;
        }

        public async ValueTask<IWorkloadCoordinatorConformanceWorker> OpenWorkerAsync(
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var client = await broker.CreateClientAsync();

            try
            {
                var connection = new FitzApplicationConnection(client, false);
                var configuration = new PortiaFitzBuilder(new ServiceCollection().AddPortia());
                _ = configuration.UseFleet(new FleetRunOptions
                {
                    MembershipSelector = _membershipSelector,
                    LeaseTtl = TimeSpan.FromSeconds(3),
                    ReconciliationInterval = TimeSpan.FromMilliseconds(100),
                    PartitionStopTimeout = TimeSpan.FromSeconds(2)
                });
                return new FitzWorkloadCoordinatorWorker(
                    client,
                    connection,
                    new FitzWorkloadCoordinator(client.Lease, configuration.Fleet!, null, null));
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }
    }

    sealed class FitzWorkloadCoordinatorWorker(
        FitzClient client,
        FitzApplicationConnection connection,
        FitzWorkloadCoordinator coordinator) : IWorkloadCoordinatorConformanceWorker
    {
        public IWorkloadCoordinator Coordinator { get; } = new Shards(coordinator);

        public async ValueTask DisposeAsync()
        {
            await connection.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // The suite drives a partition coordinator through its partitions, never through one callback per workload.
    sealed class Shards(FitzWorkloadCoordinator coordinator) : IWorkloadCoordinator, IWorkloadPartitionCoordinator
    {
        public TimeSpan ReconciliationInterval => coordinator.ReconciliationInterval;

        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        ) => throw new NotSupportedException("Fitz coordinates partitions.");

        public Task RunPartitionsAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<Func<WorkloadPartition>, WorkloadOwnership, Task> run,
            CancellationToken ct = default
        ) => coordinator.RunPartitionsAsync(workloads, run, ct);
    }

    sealed class FitzKvProjectionProbe(FitzBrokerFixture broker) : IProjectionStoreConformanceProbe
    {
        readonly string _route = "kv://portia-integration/conformance/" + Uuid.CreateVersion4();

        public CheckpointIdentity LiveIdentity { get; } = new(
            "conformance", EventStreamPattern.ForPattern("portia-integration", "projection"));

        public CheckpointIdentity RebuildIdentity { get; } = new(
            "conformance", EventStreamPattern.ForPattern("portia-integration", "projection"), "rebuild-1");

        // Every run gets its own route, so the suite starts empty without deleting a shared one.
        public ValueTask ResetAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        // Each session gets its own Fitz client: the suite's stale-checkpoint check needs two
        // genuinely independent writers, and Fitz KV allows one read-write transaction per resource
        // per session — two stores sharing one connection fail at BEGIN instead of racing, which is
        // the deployment shape a workload coordinator already prevents.
        public async ValueTask<IProjectionStoreConformanceSession> OpenSessionAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var client = await broker.CreateClientAsync();

            try
            {
                return new FitzKvProjectionSession(client,
                    new FitzKvValueRepository(client.Kv, _route, LiveIdentity.ComponentName));
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }
    }

    // One independent repository session: its own FitzKvProjectionStore instance, so each session owns
    // one Fitz KV transaction exactly as a scoped application repository would. Begin, commit, and
    // rollback all run through the real store; this only arms the suite's single injected failure.
    sealed class FitzKvProjectionSession(FitzClient client, FitzKvValueRepository repository)
        : IProjectionStoreConformanceSession, IProjectionStore
    {
        bool _failNextCommit;
        CheckpointIdentity? _identity;

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        ) => repository.LoadCheckpointAsync(identity, ct);

        public async ValueTask<IProjectionBatch> BeginAsync(
            ProjectionBatchContext context,
            CancellationToken ct = default
        )
        {
            ArgumentNullException.ThrowIfNull(context);
            _identity = context.Identity;
            return new FailableBatch(this, await repository.BeginAsync(context, ct));
        }

        public IProjectionStore Store => this;

        public ValueTask StageValueAsync(string value, CancellationToken ct = default) =>
            new(repository.StageAsync(_identity!, value, ct));

        public ValueTask<string?> ReadValueAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            repository.ReadAsync(identity, ct);

        public ValueTask FailNextCommitAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _failNextCommit = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => client.DisposeAsync();

        // Injects the suite's one commit failure at the Portia boundary; the real store's rollback
        // still runs when the suite disposes the batch, which is the behavior under test.
        sealed class FailableBatch(FitzKvProjectionSession session, IProjectionBatch inner) : IProjectionBatch
        {
            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                if (session._failNextCommit)
                {
                    session._failNextCommit = false;
                    throw new IOException("Injected projection commit failure.");
                }

                return inner.CommitAsync(checkpoint, ct);
            }

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    // A real FitzKvProjectionStore subclass that writes one application value through the shared
    // transaction, so the suite's atomicity checks cover domain data and checkpoint together.
    sealed class FitzKvValueRepository(IKvClient kv, string route, string componentName)
        : FitzKvProjectionStore(kv, route, componentName)
    {
        public Task StageAsync(CheckpointIdentity identity, string value, CancellationToken ct) =>
            Transaction.PutAsync(ValueKey(identity), Encoding.UTF8.GetBytes(value), ct);

        // A query-side read runs outside any batch, so it finds the workload's resource the same way
        // an application's read model would: through the store's own read transaction for that realm.
        public async ValueTask<string?> ReadAsync(CheckpointIdentity identity, CancellationToken ct)
        {
            await using var tx = await BeginReadAsync(identity, ct);
            var result = await tx.GetAsync(ValueKey(identity), ct);
            return result is KvFound { Value: var resultBytes } ? Encoding.UTF8.GetString(resultBytes.Span) : null;
        }

        static ReadOnlyMemory<byte> ValueKey(CheckpointIdentity identity) =>
            Encoding.UTF8.GetBytes(string.Join('\0', "value", identity.ComponentName, identity.Pattern,
                identity.RebuildId ?? string.Empty));
    }


    sealed class RecordingTerminalRequest(List<QueuedRequestFailureContext> failures)
        : IQueuedRequestTerminalHandler
    {
        public ValueTask HandleAsync(QueuedRequestFailureContext context, CancellationToken ct = default)
        {
            failures.Add(context);
            return ValueTask.CompletedTask;
        }
    }
}

// Deliberately never registered by any test — the whole point is a route no worker answers.
