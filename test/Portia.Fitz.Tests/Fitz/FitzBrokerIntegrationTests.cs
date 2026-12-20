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
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var first = new FitzRequestScheduler(firstClient.Schedule, serializer);
        var second = new FitzRequestScheduler(secondClient.Schedule, serializer);

        // Act
        const string route = "schedule://test/shared/action/run";

        // Assert
        try
        {
            Assert.Equal(route, await first.EnsureAsync(new UniversalAction(1),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.CreateSystem("replica")), TestContext.Current.CancellationToken));
            Assert.Equal(route, await second.EnsureAsync(new UniversalAction(1),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.CreateSystem("replica")), TestContext.Current.CancellationToken));
            Assert.Single(await firstClient.Schedule.ListBySelectorAsync(route, TestContext.Current.CancellationToken));

            _ = await second.EnsureAsync(new UniversalAction(2),
                new RequestScheduleOptions(new RequestScheduleSpec("0 1 * * *"), RequestActor.CreateSystem("replica")), TestContext.Current.CancellationToken);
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
        var route = await scheduler.ScheduleAsync(request,
            new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.CreateSystem("scheduler"))
            {
                RouteValues = new RequestRouteValues(realm),
                Metadata = metadata
            }, ct);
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

        // Act
        await consumer.RunAsync(ct);

        var beforeExecution = status.Observe(route);
        await runner.RunAsync(ct);

        // Assert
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

    /// <summary>Replacing a stored direct schedule preserves an already issued operation on the authorized queue.</summary>
    [Fact]
    public async Task ShouldReconcileIssuedFiringGivenStoredScheduleReplacement()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(85));
        var ct = deadline.Token;
        await using var client = await _broker.CreateClientAsync();
        var realm = "migration-" + Guid.NewGuid().ToString("N");
        var oldRoute = $"schedule://{realm}/jobs/old/run";
        var newRoute = $"schedule://{realm}/jobs/new/run";
        var registration = new RequestTransportRegistration(typeof(IdentifiedCommand),
            [RequestTransportId.Schedule, RequestTransportId.Queue], new RequestRouteAttribute("*", "jobs", "*", "run"),
            new DiscriminatorAttribute("test.identity.command"));
        var catalog = new RequestTransportCatalog([registration]);
        var serializer = TestJson.Serializer(typeof(IdentifiedCommand));
        var scheduler = new FitzRequestScheduler(client.Schedule, serializer, catalog);
        var request = new IdentifiedCommand(Uuid.CreateVersion4());
        var metadata = new RequestMetadata(request.CommandId, Uuid.CreateVersion4(), Uuid.CreateVersion4());
        var oldEnvelope = serializer.Serialize(request, null, metadata, null);
        var legacy = JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(1, "migration-worker", "Portia", oldEnvelope.ToArray()),
            FitzJsonContext.Default.FitzScheduledRequestEnvelope);
        await using var subscription = await client.Schedule.SubscribeAsync(oldRoute, ct);
        await using var delivery = subscription.GetAsyncEnumerator(ct);
        _ = await client.Schedule.CreateAsync(oldRoute, "* * * * *", ScheduleDeliveryMode.Once, legacy, ct);
        var validator = new AllowScheduledRequestActorValidator();
        var handoff = new CommandHandoff(new FitzRequestQueuePublisher(client.Queue, serializer, catalog));
        var handler = new IdentifiedCommandHandler();
        using var host = TestRequestBus.Create(register: builder => builder.AddRequestHandler<IdentifiedCommandHandler>(),
            configure: collection => collection.AddSingleton(handler));
        var queue = new FitzRequestQueueConsumer(client.Queue, serializer, $"queue://{realm}/jobs/new", catalog, 2);
        var runner = new QueueRunner(new OneQueueConsumer(queue), RequestDeliveryScopes.FixedQueue(
            host.Bus, new TestRequestActorValidator()));
        IReadOnlyList<ScheduleEntry> replacements;
        bool issuedBeforeReplacement;

        // Act
        try
        {
            issuedBeforeReplacement = await delivery.MoveNextAsync();
            var issued = JsonSerializer.Deserialize(delivery.Current.Payload.Span,
                FitzJsonContext.Default.FitzScheduledRequestEnvelope)!;
            var approval = await validator.ValidateAsync(oldRoute, issued.SystemSubject, issued.SystemIssuer, ct);
            var envelope = serializer.DeserializeEnvelope(issued.RequestEnvelope);
            await scheduler.CancelAsync(oldRoute, ct);
            await handoff.EnqueueAsync(new ScheduledRequestQueueDelivery((IRequest)envelope.Request, oldRoute,
                new RequestRouteValues(realm, Resource: "new"), approval.Value, envelope.Metadata), ct);
            await runner.RunAsync(ct);
            _ = await scheduler.EnsureAsync(request,
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), approval.Value)
                {
                    RouteValues = new RequestRouteValues(realm, Resource: "new"),
                    Metadata = metadata
                }, ct);
            replacements = await client.Schedule.ListBySelectorAsync(newRoute, ct);
        }
        finally
        {
            await scheduler.CancelAsync(oldRoute, CancellationToken.None);
            await scheduler.CancelAsync(newRoute, CancellationToken.None);
        }

        // Assert
        Assert.True(issuedBeforeReplacement);
        var settled = Assert.Single(handler.Contexts);
        Assert.IsType<QueueInvocation>(settled.Invocation);
        Assert.Equal(metadata, new RequestMetadata(settled.RequestId, settled.CorrelationId, settled.CausationId));
        var replacement = Assert.Single(replacements);
        Assert.Equal(ScheduleDeliveryMode.Once, replacement.DeliveryMode);
        var stored = JsonSerializer.Deserialize(replacement.Payload.Span, FitzJsonContext.Default.FitzScheduledRequestEnvelope)!;
        Assert.Equal(FitzScheduledRequestEnvelope.QueueVersion, stored.Version);
        Assert.Equal(metadata, serializer.DeserializeEnvelope(stored.RequestEnvelope).Metadata);
        Assert.Empty(await client.Schedule.ListBySelectorAsync(oldRoute, ct));
    }

    sealed class CommandHandoff(IRequestQueuePublisher publisher) : IScheduledRequestQueueHandoff
    {
        public ValueTask EnqueueAsync(ScheduledRequestQueueDelivery delivery, CancellationToken ct) =>
            publisher.EnqueueAsync((IdentifiedCommand)delivery.Request, new RequestQueueOptions { RouteValues = delivery.RouteValues, ActorToken = "queue-token", Metadata = delivery.Metadata }, ct);
    }

    /// <summary>A real persisted schedule carries the completed producer span as its future link.</summary>
    [Fact]
    public async Task ShouldPersistScheduleProducerContextGivenRealFitzBroker()
    {
        // Arrange
        using var listener = ListenToRequests(out var activities);
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var scheduler = new FitzRequestScheduler(client.Schedule, serializer);
        const string route = "schedule://test/shared/action/run";

        // Act
        string? scheduleId = null;

        // Assert
        try
        {
            scheduleId = await scheduler.ScheduleAsync(new UniversalAction(73),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.CreateSystem("telemetry-test")), TestContext.Current.CancellationToken);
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
        var store = new FitzKvValueRepository(originalClient.Kv, route, new ProjectorIdentity(identity));

        // Assert
        _ = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken));

        await using (var repair = await repairClient.Kv.BeginAsync(resource, ct: TestContext.Current.CancellationToken))
        {
            await repair.PutAsync(key, FitzKvProjectionStore.EncodeProgress(ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
            await repair.CommitAsync(KvDurability.Sync, TestContext.Current.CancellationToken);
        }

        await using (var batch = await store.BeginAsync(
                         new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await store.StageAsync(batch.Writes!, "reused", CancellationToken.None);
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

    /// <summary>Uses the event name and schema version for filtering and preserves untagged writes.</summary>
    [Fact]
    public async Task ShouldFilterTaggedEventGivenMixedWriterHistory()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        const string eventName = "test.value.changed";
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueChanged>(1, eventName));
        var store = new FitzEventStore(client.Stream, serializer);
        var aggregateId = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("portia-integration", $"event-filter-{aggregateId}", aggregateId.ToString());
        var route = stream.ToString();
        var oldEvent = new ValueChanged(1);
        oldEvent.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, 1, DateTimeOffset.UtcNow));

        await using (var session = await client.Stream.BeginAsync(route, ct: ct))
        {
            _ = await session.AppendAsync(0, serializer.Serialize(oldEvent), Encoding.UTF8.GetBytes(route), ct: ct);
            await session.CommitAsync(StreamCommitMode.Sync, ct);
        }

        var newEvent = new ValueChanged(2);
        newEvent.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, 2, DateTimeOffset.UtcNow));
        await store.AppendAsync(stream, 1, [newEvent], ct);
        var nextSerializer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueChanged>(2, eventName));
        var nextStore = new FitzEventStore(client.Stream, nextSerializer);
        var nextEvent = new ValueChanged(3);
        nextEvent.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, 3, DateTimeOffset.UtcNow));
        await nextStore.AppendAsync(stream, 2, [nextEvent], ct);
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var options = new StreamReadOptions
        {
            Filter = new StreamFilterSet
            {
                Clauses = [new StreamFilterClause { Kind = StreamFilterClauseKind.NotEquals, Value = "1:test.value.changed" }]
            }
        };

        // Act
        var page = await client.Stream.ReadAsync(pattern.ToString(), 0, StreamReadMode.Replay, options, ct).FirstAsync(ct);

        // Assert
        Assert.Collection(page.Items,
            item =>
            {
                Assert.Equal(StreamReadItemKind.Event, item.Kind);
                Assert.Equal(oldEvent.Metadata, serializer.Deserialize(Assert.IsType<StreamRecord>(item.Record).Body).Metadata);
            },
            item =>
            {
                Assert.Equal(StreamReadItemKind.Filtered, item.Kind);
                Assert.Equal(StreamFilteredReason.ServerFilter, item.Reason);
                Assert.Equal(1UL, item.Offset);
            },
            item =>
            {
                Assert.Equal(StreamReadItemKind.Event, item.Kind);
                Assert.Equal(nextEvent.Metadata, nextSerializer.Deserialize(Assert.IsType<StreamRecord>(item.Record).Body).Metadata);
            });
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
        var resultOutcome = await sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: TestContext.Current.CancellationToken);

        // Assert
        var result = Assert.IsType<RemoteRequestOutcome<int>.Completed>(resultOutcome).Result;
        Assert.True(result.IsSuccess);
        Assert.Equal(7, result.Value);
        // The terminal response can arrive before the server records completion telemetry.
        using var telemetryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (deliveries.IsEmpty)
            await Task.Delay(10, telemetryDeadline.Token);

        AssertParentedFitzTopology(activities, "test.rpc.get-value", "rpc");
        AssertCompletedDelivery(deliveries, "test.rpc.get-value", "rpc");
    }

    /// <summary>The explicit RPC declaration interoperates with the existing request and result envelopes.</summary>
    [Fact]
    public async Task ShouldRoundTripExistingWireContractGivenExplicitRpcDeclaration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        const string route = "rpc://test/rpc/value/get";
        var oldRequest = """
            {
              "version": 2,
              "contract": "test.rpc.get-value",
              "contract_version": 1,
              "payload": {},
              "metadata": {
                "request_id": "08d27a91-88ab-4df5-b640-c5300b8a206f",
                "correlation_id": "08d27a91-88ab-4df5-b640-c5300b8a206f"
              }
            }
            """u8.ToArray();
        var oldResponse = """{"is_success":true,"value":7}"""u8.ToArray();
        await using var workerClient = await _broker.CreateClientAsync();
        await using var callerClient = await _broker.CreateClientAsync();
        using var busHost = TestRequestBus.Create(register: application =>
            _ = application.AddRequestActorPolicy<RpcGetValue>(RequestActorPolicy.Public));
        var server = new FitzRpcRequestServer(workerClient.Rpc, busHost.ScopeFactory);
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        var sender = new FitzRemoteRequestSender(callerClient.Rpc, serializer, serializer);
        var receivedReplies = new List<RpcResponseFrame>();
        ReadOnlyMemory<byte> receivedRequest = default;

        // Act
        await using (var registration = await server.RegisterAsync<RpcGetValue, int>(ct))
        {
            await foreach (var reply in callerClient.Rpc.CallStreamingAsync(route, oldRequest, ct).WithCancellation(ct))
                receivedReplies.Add(reply);
        }

        await using var oldWorker = await workerClient.Rpc.RegisterWorkerAsync(route, async (request, writer, token) =>
        {
            receivedRequest = request.Body;
            await writer.SendAsync(oldResponse, true, token);
        }, ct: ct);
        var typedReply = await sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: ct);

        // Assert
        var result = Assert.IsType<RemoteRequestOutcome<int>.Completed>(typedReply).Result;
        Assert.Equal(7, result.Value);
        Assert.Equal(oldResponse, Assert.Single(receivedReplies).Body.ToArray());
        using var document = JsonDocument.Parse(receivedRequest);
        var envelope = document.RootElement;
        Assert.Equal(2, envelope.GetProperty("version").GetInt32());
        Assert.Equal("test.rpc.get-value", envelope.GetProperty("contract").GetString());
        Assert.Equal(1, envelope.GetProperty("contract_version").GetInt32());
        Assert.Empty(envelope.GetProperty("payload").EnumerateObject());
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
        var serializer = TestJson.Serializer(RequestTransportId.Queue, typeof(UniversalAction));
        var handler = new UniversalActionHandler();
        using var busHost = TestRequestBus.Create(universalActionHandler: handler);
        var consumer = new FitzRequestQueueConsumer(workerClient.Queue, serializer, route,
            TestJson.Catalog(RequestTransportId.Queue, typeof(UniversalAction)), 5,
            TimeSpan.FromMilliseconds(100));
        var runner = new QueueRunner(new OneQueueConsumer(consumer),
            RequestDeliveryScopes.FixedQueue(busHost.Bus, new TestRequestActorValidator()));
        var publisher = new FitzRequestQueuePublisher(callerClient.Queue, serializer);

        await publisher.EnqueueAsync(new UniversalAction(74), new RequestQueueOptions { ActorToken = "valid-token" }, TestContext.Current.CancellationToken);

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

        await publisher.EnqueueAsync(new UniversalAction(76), new RequestQueueOptions { ActorToken = "expired-token" }, TestContext.Current.CancellationToken);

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
        await publisher.EnqueueAsync(new UniversalAction(82), new RequestQueueOptions(TtlHours: 1) { ActorToken = "valid-token", Metadata = metadata }, ct);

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

    /// <summary>Native notices carry optional app-owned signals directly between online subscribers.</summary>
    [Fact]
    public async Task ShouldBroadcastOptionalSignalGivenNativeFitzSubscribers()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await using var first = await _broker.CreateClientAsync();
        await using var second = await _broker.CreateClientAsync();
        await using var publisher = await _broker.CreateClientAsync();
        var route = $"notice://test/signals/{Uuid.CreateVersion4()}";
        await using var firstSubscription = await first.Notice.SubscribeAsync(route, deadline.Token);
        await using var secondSubscription = await second.Notice.SubscribeAsync(route, deadline.Token);
        await using var firstMessage = firstSubscription.GetAsyncEnumerator(deadline.Token);
        await using var secondMessage = secondSubscription.GetAsyncEnumerator(deadline.Token);
        var body = "invalidate"u8.ToArray();

        // Act
        await publisher.Notice.PublishWithAckAsync(route, body, deadline.Token);
        var received = await Task.WhenAll(firstMessage.MoveNextAsync().AsTask(), secondMessage.MoveNextAsync().AsTask());

        // Assert
        Assert.All(received, available => Assert.True(available));
        Assert.Equal(route, firstMessage.Current.Route);
        Assert.Equal(route, secondMessage.Current.Route);
        Assert.Equal(body, firstMessage.Current.Body.ToArray());
        Assert.Equal(body, secondMessage.Current.Body.ToArray());
    }

    /// <summary>Each queue recipient validates its credential and receives only its own operation.</summary>
    [Fact]
    public async Task ShouldAuthorizeEachRecipientGivenIndependentQueueDeliveries()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await _broker.CreateClientAsync();
        var first = "recipient-" + Uuid.CreateVersion4();
        var second = "recipient-" + Uuid.CreateVersion4();
        var registration = new RequestTransportRegistration(typeof(UniversalAction), [RequestTransportId.Queue],
            new RequestRouteAttribute("test", "recipient-migration", "*", "run"),
            new DiscriminatorAttribute("test.shared.universal-action"));
        var serializer = new JsonRequestSerializer([registration], TestJson.Options());
        var publisher = new FitzRequestQueuePublisher(client.Queue, serializer);
        var firstHandler = new UniversalActionHandler();
        var secondHandler = new UniversalActionHandler();
        using var firstHost = TestRequestBus.Create(universalActionHandler: firstHandler);
        using var secondHost = TestRequestBus.Create(universalActionHandler: secondHandler);
        var firstId = RequestMetadata.Create();
        var secondId = RequestMetadata.Create();
        RequestMetadata? firstObserved = null;
        RequestMetadata? secondObserved = null;
        var firstWorker = Worker(first, firstHost.Bus, request => firstObserved = request.Metadata);
        var secondWorker = Worker(second, secondHost.Bus, request => secondObserved = request.Metadata);
        await publisher.EnqueueAsync(new UniversalAction(1), new RequestQueueOptions
        {
            ActorToken = "valid-token",
            RouteValues = new RequestRouteValues(Resource: first),
            Metadata = firstId
        }, ct);
        await publisher.EnqueueAsync(new UniversalAction(2), new RequestQueueOptions
        {
            ActorToken = "invalid-token",
            RouteValues = new RequestRouteValues(Resource: second),
            Metadata = secondId
        }, ct);

        // Act
        await firstWorker.RunAsync(ct);
        await secondWorker.RunAsync(ct);

        // Assert
        Assert.Equal(1, Assert.Single(firstHandler.HandledValues));
        Assert.Empty(secondHandler.HandledValues);
        Assert.Equal(firstId, firstObserved);
        Assert.Equal(secondId, secondObserved);

        QueueRunner Worker(string resource, IRequestBus bus, Action<IQueuedRequest> observe) =>
            new(new OneQueueConsumer(new FitzRequestQueueConsumer(client.Queue, serializer,
                    $"queue://test/recipient-migration/{resource}", serializer.Catalog, visibilityTimeoutSeconds: 3,
                    waitDuration: TimeSpan.FromMilliseconds(100)), observe),
                RequestDeliveryScopes.FixedQueue(bus, new TestRequestActorValidator("invalid-token")));
    }

    /// <summary>The broker promptly reports a call that cannot complete without a registered worker.</summary>
    [Fact]
    public async Task ShouldReportUnknownPromptlyGivenNoRegisteredWorker()
    {
        // Arrange
        await using var client = await _broker.CreateClientAsync();
        var serializer = TestJson.Serializer(typeof(NoWorkerRegisteredPing));
        var sender = new FitzRemoteRequestSender(client.Rpc, serializer, serializer);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var elapsed = Stopwatch.StartNew();

        // Act
        var outcome = await sender.SendAsync(new NoWorkerRegisteredPing(), ct: cts.Token);

        // Assert
        _ = Assert.IsType<RemoteRequestOutcome.OutcomeUnknown>(outcome);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"Broker rejection took {elapsed.Elapsed}.");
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
                    new FitzWorkloadCoordinator(connection, configuration, null, null));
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
        IWorkloadCoordinator coordinator) : IWorkloadCoordinatorConformanceWorker
    {
        public IWorkloadCoordinator Coordinator { get; } = coordinator;

        public async ValueTask DisposeAsync()
        {
            await connection.DisposeAsync();
            await client.DisposeAsync();
        }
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

            return new FitzKvProjectionSession(client, _route);
        }
    }

    // Each conformance source declares its own repository within the session's client.
    sealed class FitzKvProjectionSession(FitzClient client, string route)
        : IProjectionStoreConformanceSession, IProjectionStore
    {
        readonly Dictionary<(string, EventStreamPattern), FitzKvValueRepository> _repositories = [];
        bool _failNextCommit;

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        ) => Repository(identity).LoadCheckpointAsync(identity, ct);

        public async ValueTask<IProjectionBatch> BeginAsync(
            ProjectionBatchContext context,
            CancellationToken ct = default
        )
        {
            ArgumentNullException.ThrowIfNull(context);
            return new FailableBatch(this, await Repository(context.Identity).BeginAsync(context, ct));
        }

        public IProjectionStore Store => this;

        public ValueTask StageValueAsync(ProjectionWriteBatch batch, string value, CancellationToken ct = default) =>
            new(Repository(batch.Identity).StageAsync(batch, value, ct));

        public ValueTask<string?> ReadValueAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            Repository(identity).ReadAsync(identity, ct);

        FitzKvValueRepository Repository(CheckpointIdentity identity)
        {
            var source = (identity.ComponentName, identity.Pattern);

            if (!_repositories.TryGetValue(source, out var repository))
            {
                repository = new FitzKvValueRepository(client.Kv, route, new ProjectorIdentity(identity.ComponentName, identity.Pattern));
                _repositories.Add(source, repository);
            }

            return repository;
        }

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
            public ProjectionWriteBatch? Writes => inner.Writes;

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
    sealed class FitzKvValueRepository(IKvClient kv, string route, ProjectorIdentity identity)
        : FitzKvProjectionStore(kv, route, identity)
    {
        public Task StageAsync(ProjectionWriteBatch batch, string value, CancellationToken ct) =>
            GetBatchTransaction(batch).PutAsync(ValueKey(batch.Identity), Encoding.UTF8.GetBytes(value), ct);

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
