using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>
///     Verifies that <c>Portia.DependencyInjection</c>'s (and, for
///     <see cref="FleetPartitionRunner" />, <c>Portia.Fitz</c>'s) hosting extensions actually start
///     and stop the runner they wire up — not just that DI resolves it, but that a real
///     <see cref="IHostedService" /> calling <c>StartAsync</c>/<c>StopAsync</c> makes the runner do
///     its job and shut down cleanly. Before this, nothing in Portia called any runner's
///     <c>RunAsync</c> automatically at all; an app had to write this glue itself.
/// </summary>
public sealed class PortiaHostingServiceCollectionExtensionsTests
{
    /// <summary>Schedule declarations do not add startup work to API-only hosts.</summary>
    [Fact]
    public void ShouldLeaveStartupSchedulesDormantGivenNoWorkers()
    {
        // Arrange
        var scheduler = new RecordingStartupScheduler();
        var services = new ServiceCollection();
        _ = services.AddSingleton(TestJson.Catalog(RequestTransportId.Schedule, typeof(FitzHostedRequest)));
        _ = services.AddSingleton<IRequestScheduler>(scheduler);
        _ = services.AddPortia().AddRequestSchedule(new FitzHostedRequest(),
            new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.System)
            {
                RouteValues = new RequestRouteValues("tenant-123")
            });

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        Assert.DoesNotContain(provider.GetServices<IHostedService>(),
            service => service is RequestScheduleStartupService);
        Assert.Empty(scheduler.Requests);
    }

    /// <summary>Worker startup ensures declarations once and in registration order.</summary>
    [Fact]
    public async Task ShouldEnsureStartupSchedulesSequentiallyGivenWorkersStart()
    {
        // Arrange
        var scheduler = new RecordingStartupScheduler();
        var services = new ServiceCollection();
        _ = services.AddSingleton(TestJson.Catalog(RequestTransportId.Schedule, typeof(FitzHostedRequest)));
        _ = services.AddSingleton<IRequestScheduler>(scheduler);
        _ = services.AddPortia()
            .AddRequestSchedule(new FitzHostedRequest(),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.System)
                {
                    RouteValues = new RequestRouteValues("first")
                })
            .AddRequestSchedule(new FitzHostedRequest(),
                new RequestScheduleOptions(new RequestScheduleSpec("0 1 * * *"), RequestActor.System)
                {
                    RouteValues = new RequestRouteValues("second")
                })
            .AddWorkers().UseSingleProcessWorkloads();

        using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().OfType<RequestScheduleStartupService>().Single();
        var ct = TestContext.Current.CancellationToken;
        await hosted.StartAsync(ct);

        // Act
        await hosted.StartedAsync(ct);

        // Assert
        Assert.Equal(["first", "second"], scheduler.Requests);
    }

    /// <summary>A declared schedule fails startup clearly when no provider was composed.</summary>
    [Fact]
    public async Task ShouldFailWorkerStartupGivenScheduleProviderIsMissing()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton(TestJson.Catalog(RequestTransportId.Schedule, typeof(FitzHostedRequest)));
        _ = services.AddPortia().AddRequestSchedule(new FitzHostedRequest(),
            new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.System)
            {
                RouteValues = new RequestRouteValues("tenant-123")
            })
            .AddWorkers().UseSingleProcessWorkloads();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var hosted = Assert.Single(provider.GetServices<IHostedService>(),
            service => service is RequestScheduleStartupService);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => hosted.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains(nameof(IRequestScheduler), error.Message, StringComparison.Ordinal);
    }

    /// <summary>Invalid declarative identities fail startup before reaching the provider.</summary>
    [Fact]
    public async Task ShouldFailWorkerStartupGivenNonSystemScheduleActor()
    {
        // Arrange
        var scheduler = new RecordingStartupScheduler();
        var services = new ServiceCollection();
        _ = services.AddSingleton(TestJson.Catalog(RequestTransportId.Schedule, typeof(FitzHostedRequest)));
        _ = services.AddSingleton<IRequestScheduler>(scheduler);
        _ = services.AddPortia().AddRequestSchedule(new FitzHostedRequest(),
            new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), new ClaimsPrincipal())
            {
                RouteValues = new RequestRouteValues("tenant-123")
            })
            .AddWorkers().UseSingleProcessWorkloads();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var hosted = Assert.Single(provider.GetServices<IHostedService>(),
            service => service is RequestScheduleStartupService);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => hosted.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("system actor", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
    }

    /// <summary>A missing capability stops startup before the first durable schedule write.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldLeaveSchedulesUnchangedGivenLaterDeclarationWithoutCapability(bool handoff)
    {
        // Arrange
        var scheduler = new RecordingStartupScheduler();
        var first = new RequestTransportRegistration(typeof(UniversalAction),
            [RequestTransportId.Schedule], new RequestRouteAttribute("*", "startup", "schedule", "first"),
            new DiscriminatorAttribute("test.startup.schedule-first"));
        var second = new RequestTransportRegistration(typeof(FitzHostedRequest),
            [handoff ? RequestTransportId.Schedule : RequestTransportId.Callable],
            new RequestRouteAttribute("*", "startup", "schedule", "second"),
            new DiscriminatorAttribute("test.startup.schedule-second"));
        var services = new ServiceCollection();
        _ = services.AddSingleton(new RequestTransportCatalog([first, second]));
        _ = services.AddSingleton<IRequestScheduler>(scheduler);
        var spec = new RequestScheduleSpec("0 0 * * *");
        _ = services.AddPortia()
            .AddRequestSchedule(new UniversalAction(1), new RequestScheduleOptions(spec, RequestActor.System)
            {
                RouteValues = new RequestRouteValues("first")
            })
            .AddRequestSchedule(new FitzHostedRequest(),
                new RequestScheduleOptions(spec with { EnqueueOnFiring = handoff }, RequestActor.System)
                {
                    RouteValues = new RequestRouteValues("second")
                })
            .AddWorkers().UseSingleProcessWorkloads();

        using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().OfType<RequestScheduleStartupService>().Single();
        var ct = TestContext.Current.CancellationToken;

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            await hosted.StartAsync(ct);
            await hosted.StartedAsync(ct);
        });

        // Assert
        Assert.Contains(handoff ? "'queue'" : "'schedule'", Assert.IsAssignableFrom<InvalidOperationException>(error).Message,
            StringComparison.Ordinal);
        Assert.Empty(scheduler.Requests);
    }

    /// <summary>Provider persistence failures propagate and stop worker startup.</summary>
    [Fact]
    public async Task ShouldFailWorkerStartupGivenSchedulePersistenceFails()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton(TestJson.Catalog(RequestTransportId.Schedule, typeof(FitzHostedRequest)));
        _ = services.AddSingleton<IRequestScheduler>(new RecordingStartupScheduler
        { Failure = new IOException("broker unavailable") });
        _ = services.AddPortia().AddRequestSchedule(new FitzHostedRequest(),
            new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.System)
            {
                RouteValues = new RequestRouteValues("tenant-123")
            })
            .AddWorkers().UseSingleProcessWorkloads();

        using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().OfType<RequestScheduleStartupService>().Single();
        var ct = TestContext.Current.CancellationToken;
        await hosted.StartAsync(ct);

        // Act
        var error = await Record.ExceptionAsync(() => hosted.StartedAsync(ct));

        // Assert
        Assert.Equal("broker unavailable", Assert.IsType<IOException>(error).Message);
    }

    /// <summary>Hosted composition fails before serving when permission-protected requests have no evaluator.</summary>
    [Fact]
    public async Task ShouldRequirePermissionEvaluatorAtStartupGivenPermissionProtectedRequests()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddFrameworkTests();

        // Act
        using var host = builder.Build();

        // Assert
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.StartsWith("IPermissionEvaluator is required by permission-protected request types: ",
            failure.Message, StringComparison.Ordinal);
        var permissionProtected = new[]
        {
            typeof(GetOrder), typeof(GuardedAction), typeof(GuardedAndAuthorizedAction), typeof(GuardedQuery),
            typeof(GuardedSequence), typeof(HttpGuardedAction), typeof(HttpGuardedQueueAction),
            typeof(TelemetryGuardedAction), typeof(TelemetryGuardedSequence)
        }.Select(type => type.FullName!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(permissionProtected, failure.Message[(failure.Message.IndexOf(':') + 1)..].TrimEnd('.').Trim()
            .Split(", "));
    }

    /// <summary>A registered evaluator satisfies hosted startup without constructing it eagerly.</summary>
    [Fact]
    public async Task ShouldAcceptPermissionProtectedRequestsGivenPermissionEvaluatorAtStartup()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddFrameworkTests();
        _ = builder.Services.AddScoped<IPermissionEvaluator>(_ =>
            throw new InvalidOperationException("Startup must not resolve a scoped evaluator."));
        using var host = builder.Build();

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
        });

        // Assert
        Assert.Null(exception);
    }

    /// <summary>A composition without permission-protected requests has no permission-evaluator requirement.</summary>
    [Fact]
    public async Task ShouldNotRequirePermissionEvaluatorGivenNoPermissionProtectedRequests()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia();
        using var host = builder.Build();

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
        });

        // Assert
        Assert.Null(exception);
    }

    /// <summary>A failing worker contribution leaves the target collection unchanged.</summary>
    [Fact]
    public void ShouldStageAllWorkerRegistrationsGivenMultipleRegistrationsBeforeApplyingAny()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia()
            .ConfigureWorker("first", staged => staged.AddSingleton<StagedWorkerMarker>())
            .ConfigureWorker("broken", Throw);

        // Act
        var before = services.Count;

        // Assert
        var error = Assert.Throws<InvalidOperationException>(portia.AddWorkers);

        Assert.Equal("broken worker", error.Message);
        Assert.Equal(before, services.Count);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(StagedWorkerMarker));

        static void Throw(IServiceCollection _)
        {
            throw new InvalidOperationException("broken worker");
        }
    }

    /// <summary>
    ///     A worker declaration's <c>TryAdd*</c> defers to the application's own registration whether it
    ///     is declared before or after <c>AddWorkers()</c>.
    /// </summary>
    /// <param name="declaredAfterActivation">Whether the worker declaration follows <c>AddWorkers()</c>.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldKeepApplicationRegistrationsGivenWorkerDefaults(bool declaredAfterActivation)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IWorkerDefaultProbe, ApplicationProbe>();
        _ = services.AddHostedService<ProbeHostedService>();
        var portia = services.AddPortia();

        if (declaredAfterActivation)
            _ = portia.AddWorkers();

        _ = portia.ConfigureWorker("defaults", worker =>
        {
            worker.TryAddSingleton<IWorkerDefaultProbe, WorkerDefaultProbe>();
            _ = worker.AddHostedService<ProbeHostedService>();
        });

        if (!declaredAfterActivation)
            _ = portia.AddWorkers();

        // Act

        using var provider = services.BuildServiceProvider();

        // Assert
        _ = Assert.IsType<ApplicationProbe>(provider.GetRequiredService<IWorkerDefaultProbe>());
        _ = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IWorkerDefaultProbe));
        _ = Assert.Single(services, descriptor => descriptor.ImplementationType == typeof(ProbeHostedService));
    }

    /// <summary>
    ///     A declaration may register through the application's own collection or builder, not only through the
    ///     collection it is given; activation keeps those registrations.
    /// </summary>
    [Fact]
    public void ShouldKeepDeclarationRegistrationsGivenApplicationCollection()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        _ = portia.ConfigureWorker("coordination", _ => portia.UseSingleProcessWorkloads());
        _ = portia.ConfigureWorker("probe", _ => services.AddSingleton<IWorkerDefaultProbe, ApplicationProbe>());

        // Act
        _ = portia.AddWorkers();

        // Assert
        _ = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IWorkloadCoordinator));
        _ = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IWorkerDefaultProbe));
    }

    /// <summary>Shared setup that repeats the single-process opt-in still registers exactly one coordinator.</summary>
    [Fact]
    public void ShouldRegisterOneCoordinatorGivenSingleProcessWorkloadsIsRepeated()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().UseSingleProcessWorkloads().AddWorkers();

        // Act
        _ = services.AddPortia().UseSingleProcessWorkloads();

        // Assert
        _ = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IWorkloadCoordinator));
    }

    /// <summary>A replacement serializer remains outside Portia's JSON-upcaster policy.</summary>
    [Fact]
    public async Task ShouldSkipJsonUpcasterPolicyGivenCustomSerializer()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddWorkers().UseSingleProcessWorkloads();
        _ = services.AddSingleton<IJsonDomainEventUpcaster>(new RecordingUpcaster(string.Empty, 0));
        _ = services.AddSingleton<IDomainEventSerializer>(new PassthroughDomainEventSerializer());

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var validator = Assert.Single(provider.GetServices<IHostedService>(),
            service => service is not BackgroundService);
        await validator.StartAsync(TestContext.Current.CancellationToken);

        _ = Assert.IsType<PassthroughDomainEventSerializer>(provider.GetRequiredService<IDomainEventSerializer>());
    }

    /// <summary>API-only hosts validate the default serializer before serving requests.</summary>
    [Fact]
    public async Task ShouldRejectInvalidUpcastersGivenNoWorkers()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia();
        _ = builder.Services.AddSingleton<IJsonDomainEventUpcaster>(new RecordingUpcaster(string.Empty, 0));

        // Act
        using var host = builder.Build();

        // Assert
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Invalid JSON domain-event upcaster registrations", exception.Message,
            StringComparison.Ordinal);
    }

    /// <summary>
    ///     Rejects an invalid reactor batch size during registration rather than deferring the error
    ///     until the hosted service is resolved and enters its retry loop.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ShouldRejectRegistrationGivenNonPositiveReactorBatchSize(int maxBatchSize)
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var thrown = Record.Exception(() =>
            services.AddPortia().AddReactor<TestReactor>("TestReactor", TestReactor.Source,
                o => o.Processing = new ProjectionRunOptions { MaxBatchSize = maxBatchSize }));

        // Assert
        var exception = Assert.IsType<ArgumentOutOfRangeException>(thrown);
        Assert.Equal(nameof(ProjectionRunOptions.MaxBatchSize), exception.ParamName);
        Assert.DoesNotContain(services, item => item.ServiceType == typeof(WorkloadRegistration));
    }

    /// <summary>
    ///     Verifies that <c>AddPortiaQueueRunner</c> actually dispatches a queued request once the
    ///     hosted service starts.
    /// </summary>
    [Fact]
    public async Task ShouldDispatchQueuedRequestGivenHostedServiceStarts()
    {
        // Arrange
        var handler = new ChangeValueHandler();
        var services = new ServiceCollection();
        using var busHost = PortiaTestBus.Create(handler);
        _ = services.AddSingleton(busHost.Bus);
        _ = services.AddSingleton<IRequestQueueConsumer>(new HostingFakeQueueConsumer([new ChangeValue(42)]));
        _ = services.AddSingleton<IRequestActorValidator>(new TestRequestActorValidator());
        _ = services.AddSingleton<IQueuedRequestTerminalHandler>(new HostingTerminalHandler());
        _ = services.AddPortiaQueueRunner();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var hostedService = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());
        await hostedService.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => handler.LastValue == 42);
        await hostedService.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(42, handler.LastValue);
    }

    /// <summary>
    ///     Verifies that <c>AddPortiaMultiTenantRunner</c> resolves a typed workload in its own scope
    ///     and disposes that scope when the tenant stops.
    /// </summary>
    [Fact]
    public async Task ShouldRunScopedTenantWorkloadGivenHostedServiceStarts()
    {
        // Arrange
        var state = new HostingWorkloadState();
        var services = new ServiceCollection();
        _ = services.AddSingleton<ITenantDirectory>(new HostingFakeTenantDirectory([new TenantId("acme")]));
        _ = services.AddSingleton(state);
        _ = services.AddScoped<HostingTenantWorkload>();
        _ = services.AddPortiaMultiTenantRunner<HostingTenantWorkload>();

        // Act
        using var provider = services.BuildServiceProvider(true);

        // Assert
        var hostedService = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());
        await hostedService.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => state.StartedTenants.Count == 1);
        await hostedService.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal([new TenantId("acme")], state.StartedTenants);
        Assert.Equal([new TenantId("acme")], state.StoppedTenants);
        _ = Assert.Single(state.WorkloadInstances);
    }

    /// <summary>
    ///     Verifies that <c>AddPortiaProjectorRunner</c> runs a pass and resumes from the checkpoint
    ///     committed atomically by the projection target.
    /// </summary>
    [Fact]
    public async Task ShouldRunProjectorPassAndSaveCheckpointGivenHostedServiceStarts()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [Committed(new ValueChanged(42), id, 1)], TestContext.Current.CancellationToken);
        var target = new RecordingProjectionTarget();

        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddFrameworkTests();
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        _ = services.AddPortia()
            .AddTestProjector<TestProjector>("test-projector", TestProjector.Source,
                o => o.PollInterval = TimeSpan.FromMilliseconds(20))
            .AddWorkers().UseSingleProcessWorkloads();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var hostedService = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());
        await hostedService.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => target.Projection.Value == 42);
        await hostedService.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(42, target.Projection.Value);
        Assert.Equal(await store.CursorAfterAsync(EventStreamPattern.ForPattern("test", "projectors"), 1),
            (await target.LoadCheckpointAsync(new CheckpointIdentity("test-projector",
                EventStreamPattern.ForPattern("test", "projectors")), TestContext.Current.CancellationToken)).Cursor);
    }

    /// <summary>
    ///     Verifies a late adapter failure after an atomic projection commit reloads the target's
    ///     authoritative checkpoint before retrying, so the committed event is not applied twice.
    /// </summary>
    [Fact]
    public async Task ShouldNotReplayCommittedBatchGivenLateCommitFailure()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [Committed(new ValueChanged(42), id, 1)], TestContext.Current.CancellationToken);
        var target = new LateFaultProjectionTarget();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddFrameworkTests();
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        _ = services.AddPortia()
            .AddTestProjector<TestProjector>("test-projector", TestProjector.Source,
                o => o.PollInterval = TimeSpan.FromMilliseconds(10))
            .AddWorkers().UseSingleProcessWorkloads();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var hostedService = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        await hostedService.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => target.CommitAttempts == 1);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await hostedService.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, target.Projection.HandlerCount);
        Assert.Equal(await store.CursorAfterAsync(EventStreamPattern.ForPattern("test", "projectors"), 1),
            (await target.LoadCheckpointAsync(new CheckpointIdentity("test-projector",
                EventStreamPattern.ForPattern("test", "projectors")), TestContext.Current.CancellationToken)).Cursor);
    }

    /// <summary>
    ///     Verifies a transient failure while reloading the authoritative checkpoint remains inside
    ///     the polling loop. The service must retry the load and must not run another projector pass
    ///     from its stale in-memory checkpoint while the target remains unavailable.
    /// </summary>
    [Fact]
    public async Task ShouldRetryCheckpointReloadWithoutReplayGivenStaleCheckpoint()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(stream, 0, [Committed(new ValueChanged(42), id, 1)], TestContext.Current.CancellationToken);
        var target = new TransientReloadFailureProjectionTarget();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddFrameworkTests();
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source,
            o => { o.PollInterval = TimeSpan.FromMilliseconds(10); }).AddWorkers().UseSingleProcessWorkloads();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var hostedService = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());
        await hostedService.StartAsync(TestContext.Current.CancellationToken);
        var executeTask = hostedService.ExecuteTask
                          ?? throw new InvalidOperationException("The projector hosted service did not start.");
        var firstCompletion = await Task.WhenAny(target.CheckpointReloaded, executeTask);
        Assert.Same(target.CheckpointReloaded, firstCompletion);
        await target.CheckpointReloaded;
        await hostedService.StopAsync(TestContext.Current.CancellationToken);

        Assert.False(executeTask.IsFaulted);
        Assert.True(target.LoadAttempts >= 3);
        Assert.Equal(1, target.Projection.HandlerCount);
        Assert.Equal(await store.CursorAfterAsync(EventStreamPattern.ForPattern("test", "projectors"), 1),
            (await target.LoadCheckpointAsync(new CheckpointIdentity("test-projector",
                EventStreamPattern.ForPattern("test", "projectors")), TestContext.Current.CancellationToken)).Cursor);
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);

        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.True(condition());
    }

    static T Committed<T>(T ev, Uuid aggregateId, ulong aggregateVersion)
        where T : DomainEvent
    {
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, aggregateVersion,
            DateTimeOffset.UtcNow));
        return ev;
    }

    sealed class HostingFakeQueueConsumer(IReadOnlyList<IRequest> items) : IRequestQueueConsumer
    {
        public async IAsyncEnumerable<IQueuedRequest> ReadAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new HostingFakeQueuedRequest(item);
            }

            // Blocks after the last item instead of completing, matching a real queue consumer
            // (which never runs out — it waits for more work) so the hosted service's RunAsync
            // loop stays alive until the test explicitly stops it, not because it ran dry.
            await using (ct.Register(static () => { }))
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
    }

    sealed class HostingFakeQueuedRequest(IRequest request) : IQueuedRequest
    {
        public RequestMetadata Metadata { get; } = RequestMetadata.Create();
        public RequestInvocation Invocation => new QueueInvocation("queue://test/work/item", Attempt);
        public IRequest Request { get; } = request;

        public string? ActorToken => "valid-token";

        public uint Attempt => 1;

        public ValueTask CompleteAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask AbandonAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask RetryAsync(TimeSpan delay, CancellationToken ct = default) => AbandonAsync(ct);
    }

    interface IWorkerDefaultProbe;

    sealed class ApplicationProbe : IWorkerDefaultProbe;

    sealed class WorkerDefaultProbe : IWorkerDefaultProbe;

    sealed class ProbeHostedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    sealed class HostingTerminalHandler : IQueuedRequestTerminalHandler
    {
        public ValueTask HandleAsync(QueuedRequestFailureContext context, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }

    sealed class HostingFakeTenantDirectory(IReadOnlyList<TenantId> initial) : ITenantDirectory
    {
        public async IAsyncEnumerable<TenantId> GetActiveTenantsAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var tenantId in initial)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return tenantId;
            }
        }

        public async IAsyncEnumerable<TenantLifecycleChange> WatchAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (ct.Register(() => tcs.TrySetResult()))
                await tcs.Task.ConfigureAwait(false);

            yield break;
        }
    }
}
