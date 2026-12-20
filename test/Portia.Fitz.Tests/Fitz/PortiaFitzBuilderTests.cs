using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Verifies deployment-level Fitz listener discovery from selected request handlers.</summary>
public sealed class PortiaFitzBuilderTests
{
    /// <summary>An application-supplied coordinator owns workload identity independently of Fitz.</summary>
    [Fact]
    public async Task ShouldAllowWorkloadsGivenCustomCoordinatorWithoutFleetIdentity()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IWorkloadCoordinator, CustomCoordinator>();
        _ = services.AddSingleton<IEventStore>(new InMemoryEventStore());
        var application = services.AddPortia();
        _ = application.AddTestProjector<TestProjector>("projection", TestProjector.Source);
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws"))).AddWorkers();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>(), service => service is FitzApplicationWorkers));

        await lifecycle.StartingAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Workloads using the effective Fitz coordinator still require a fleet identity.</summary>
    [Fact]
    public async Task ShouldRejectWorkloadsGivenFitzCoordinationWithoutFleetIdentity()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IEventStore>(new InMemoryEventStore());
        var application = services.AddPortia();
        _ = application.AddTestProjector<TestProjector>("projection", TestProjector.Source);
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws"))).AddWorkers();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>(), service => service is FitzApplicationWorkers));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => lifecycle.StartingAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Fitz:ApplicationName", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Queue workers can start without an optional terminal failure observer.</summary>
    [Fact]
    public async Task ShouldAllowQueueWorkerStartupGivenNoTerminalHandler()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")),
            fitz => _ = fitz.AddQueueRoute<FitzHostedRequest>()).AddWorkers();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>(), service => service is FitzApplicationWorkers));

        await lifecycle.StartingAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Exposure never supplies a default actor policy to a request.</summary>
    [Fact]
    public async Task ShouldRejectQueueStartupGivenMissingComposedActorPolicy()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")),
            fitz => _ = fitz.AddQueueRoute<FitzHostedRequest>()).AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().OfType<FitzApplicationWorkers>().Single();

        // Act
        var error = await Record.ExceptionAsync(() => worker.StartingAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("requires a composed actor policy", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(FitzHostedRequest), failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A scoped terminal observer remains available to queue workers.</summary>
    [Fact]
    public async Task ShouldAllowQueueWorkerStartupGivenScopedTerminalHandler()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        _ = services.AddScoped<IQueuedRequestTerminalHandler, TestTerminalHandler>();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")),
            fitz => _ = fitz.AddQueueRoute<FitzHostedRequest>()).AddWorkers();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>(), service => service is FitzApplicationWorkers));

        await lifecycle.StartingAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A handoff participates in fleet admission before the first schedule fires.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("application.queue")]
    public async Task ShouldRegisterQueueBudgetGivenHostedScheduleHandoff(string? dependency)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        _ = services.AddScoped<IScheduledRequestQueueHandoff>(_ => throw new InvalidOperationException("No firing yet."));
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue, RequestTransportId.Schedule]));
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")));
        _ = application.AddFitz(client, fitz =>
        {
            _ = fitz.AddScheduledWorkers();

            if (dependency is not null)
                _ = fitz.UseScheduleQueueDependency(dependency);
        }).AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().OfType<FitzApplicationWorkers>().Single();
        var gate = provider.GetRequiredService<WorkerAdmission>();

        // Act
        await worker.StartingAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains(dependency ?? "fitz.queue", gate.Targets().Keys);
    }

    /// <summary>Fitz workers do not begin consuming before grouped HTTP endpoint validation completes.</summary>
    [Fact]
    public async Task ShouldDeferFitzWorkersGivenEndpointValidationPending()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        _ = services.AddScoped<IQueuedRequestTerminalHandler, TestTerminalHandler>();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")));
        _ = application.AddFitz(client, fitz => _ = fitz.AddQueueRoute<FitzHostedRequest>())
            .RemoveRequiredDependency("fitz").AddWorkers();
        await using var provider = services.BuildServiceProvider();

        var validation = provider.GetRequiredService<PortiaStartupValidationRegistry>().BeginEndpointValidation();
        var worker = provider.GetServices<IHostedService>().OfType<FitzApplicationWorkers>().Single();
        var ct = TestContext.Current.CancellationToken;
        await worker.StartAsync(ct);

        // Act
        var starting = worker.StartedAsync(ct);
        var activeBeforeValidation = worker.ExecuteTask is not null;
        validation.Complete();
        await starting.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var activeAfterValidation = worker.ExecuteTask is not null;
        await worker.StopAsync(ct);

        // Assert
        Assert.False(activeBeforeValidation);
        Assert.True(activeAfterValidation);
    }

    /// <summary>A worker stopped while its deferred start waits for validation must not start afterwards.</summary>
    [Fact]
    public async Task ShouldNotStartFitzWorkersGivenStopWhileValidationPending()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        _ = services.AddScoped<IQueuedRequestTerminalHandler, TestTerminalHandler>();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")));
        _ = application.AddFitz(client, fitz => _ = fitz.AddQueueRoute<FitzHostedRequest>())
            .RemoveRequiredDependency("fitz").AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var validation = provider.GetRequiredService<PortiaStartupValidationRegistry>().BeginEndpointValidation();
        var worker = Assert.IsType<FitzApplicationWorkers>(
            Assert.Single(provider.GetServices<IHostedService>(), service => service is FitzApplicationWorkers));
        await worker.StartAsync(TestContext.Current.CancellationToken);
        var started = worker.StartedAsync(TestContext.Current.CancellationToken);

        // Act
        await worker.StopAsync(TestContext.Current.CancellationToken);
        validation.Complete();
        await started.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        try
        {
            Assert.Null(worker.ExecuteTask);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The composition root is public, so a caller locking it must not block Fitz registration.</summary>
    [Fact]
    public async Task ShouldRegisterFitzGivenCallerHoldingApplicationLock()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia();
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")));
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (application)
            {
                _ = locked.TrySetResult();
                _ = release.Wait(TimeSpan.FromSeconds(30));
            }
        }, TestContext.Current.CancellationToken);
        await locked.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        var registration = Task.Run(() => application.AddFitz(client));
        var failure = await Record.ExceptionAsync(() => registration.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // Assert
        try
        {
            Assert.Null(failure);
        }
        finally
        {
            release.Set();
            await holder;
        }
    }

    /// <summary>Request listeners do not need workload fleet identity when no component is hosted.</summary>
    [Fact]
    public async Task ShouldAllowRequestOnlyWorkerStartupGivenNoFleetIdentity()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Callable]));
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")),
            fitz => _ = fitz.AddRpcWorkers()).AddWorkers();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>(), service => service is FitzApplicationWorkers));

        await lifecycle.StartingAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Fitz rejects terminal thresholds before connecting because attempts are unavailable.</summary>
    [Fact]
    public async Task ShouldRejectFitzStartupGivenPositiveTerminalAttempt()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.Configure<QueueRunnerOptions>(options => options.TerminalAttempt = 2);
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")),
            fitz => _ = fitz.AddQueueRoute<FitzHostedRequest>()).AddWorkers();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>(), service => service is FitzApplicationWorkers));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => lifecycle.StartingAsync(TestContext.Current.CancellationToken));

        Assert.Contains("does not expose durable attempt counts", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The portable scheduling contract is registered for Fitz transport.</summary>
    [Fact]
    public void ShouldRegisterTypedSchedulerGivenRequestClients()
    {
        // Arrange
        var services = new ServiceCollection();
        var fitz = new PortiaFitzBuilder(services.AddPortia());

        // Act
        _ = fitz.AddRequestClients();

        // Assert
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IRequestScheduler));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IScheduleClient));
    }

    /// <summary>An explicit transport selector is deployment intent, not an optional filter.</summary>
    [Fact]
    public void ShouldFailGivenNoMatchingHandlersWhenQueueWorkersAreSelected()
    {
        // Arrange
        var fitz = new PortiaFitzBuilder(new ServiceCollection().AddPortia());

        // Act
        _ = fitz.AddQueueRoute<FitzHostedRequest>();

        // Assert
        var error = Assert.Throws<InvalidOperationException>(() => _ = fitz.Workers);

        Assert.Contains("AddQueueRoute", error.Message, StringComparison.Ordinal);
        Assert.Contains("without a matching handler and queue contract", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Invalid explicit intent must fail before attempting to connect to infrastructure.</summary>
    [Fact]
    public async Task ShouldFailBeforeConnectingGivenNoMatchingHandlersWhenWorkerHostStarts()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        var application = builder.Services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Callable]));
        _ = application
            .AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")), fitz => _ = fitz.AddQueueRoute<FitzHostedRequest>())
            .AddWorkers();

        // Act
        using var host = builder.Build();

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("AddQueueRoute", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Every explicitly composed selector must resolve independently.</summary>
    [Fact]
    public void ShouldIdentifyMissingNoticeHandlersGivenQueueAndNoticeSelectorsWhenWorkersAreResolved()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.AddQueueRoute<FitzHostedRequest>().AddNoticeWorkers();

        // Assert
        var error = Assert.Throws<InvalidOperationException>(() => _ = fitz.Workers);

        Assert.Contains("AddNoticeWorkers()", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("AddQueueRoute", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Default discovery may legitimately find no inbound request handlers.</summary>
    [Fact]
    public void ShouldCreateNoRequestWorkersGivenDefaultSelectionWithNoHandlersWhenWorkersAreResolved()
    {
        // Arrange
        var fitz = new PortiaFitzBuilder(new ServiceCollection().AddPortia());

        // Act
        var workers = fitz.Workers;

        // Assert
        Assert.Empty(workers);
    }

    /// <summary>Fleet configuration alone must not silently disable the default request listeners.</summary>
    [Fact]
    public void ShouldKeepDefaultRequestWorkersGivenFleetOnlyConfigurationWhenWorkersAreResolved()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(
            Transport<FitzHostedRequest>([RequestTransportId.Callable, RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.UseFleet(new FleetRunOptions { MembershipSelector = "lease://app/members/*" });

        // Assert
        Assert.IsType<FitzRpcWorkerDefinition>(Assert.Single(fitz.Workers));
    }

    /// <summary>A workload-only deployment can explicitly opt out of the default request listeners.</summary>
    [Fact]
    public void ShouldCreateNoRequestWorkersGivenExplicitDisableWhenWorkersAreResolved()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.DisableRequestWorkers();

        // Assert
        Assert.Empty(fitz.Workers);
    }

    /// <summary>A registered request contract does not publish a queue route by itself.</summary>
    [Fact]
    public void ShouldSkipQueueWorkersGivenHandlerWithoutRouteExposure()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application).AddRequestWorkers();

        // Act
        var workers = fitz.Workers;

        // Assert
        Assert.Empty(workers);
    }

    /// <summary>A shared route accepts the contracts that the host explicitly selected.</summary>
    [Fact]
    public void ShouldSelectOnlyExposedContractGivenTwoHandlersOnSameQueueRoute()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzOutboundOnlyRequest, FitzOutboundOnlyHandler>());
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        _ = application.AddGeneratedRequest(Transport<FitzOutboundOnlyRequest>([RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application).AddQueueRoute<FitzHostedRequest>();

        // Act
        var workers = fitz.Workers;

        // Assert
        var queue = Assert.IsType<FitzQueueWorkerDefinition>(Assert.Single(workers));
        Assert.Equal("queue://app/accounts/*", queue.Route);
        Assert.Equal(typeof(FitzHostedRequest), Assert.Single(queue.ExposedContracts.Keys));
    }

    /// <summary>All declared transports are activated once while outbound-only requests are excluded.</summary>
    [Fact]
    public void ShouldCreateDeclaredWorkersOnceGivenSelectedHandlersWhenRequestWorkersAreAdded()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([
            RequestTransportId.Callable, RequestTransportId.Queue, RequestTransportId.Notice,
            RequestTransportId.Schedule
        ]));
        _ = application.AddGeneratedRequest(Transport<FitzOutboundOnlyRequest>([RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.AddRequestWorkers().AddRequestWorkers().AddQueueRoute<FitzHostedRequest>();

        // Assert
        Assert.Equal(
            [
                new FitzRpcWorkerDefinition().Key,
                "queue:queue://app/accounts/*",
                new FitzNoticeWorkerDefinition("notice://app/accounts/*").Key,
                new FitzScheduleWorkerDefinition("schedule://app/accounts/*/run").Key
            ],
            fitz.Workers.Select(worker => worker.Key));
    }

    /// <summary>Worker declaration is application intent and must not depend on composition order.</summary>
    [Fact]
    public void ShouldIncludeLaterHandlersGivenWorkersDeclaredBeforeHandlersWhenWorkersAreResolved()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia();
        var fitz = new PortiaFitzBuilder(application);
        _ = fitz.AddRequestWorkers().AddQueueRoute<FitzHostedRequest>();

        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);

        // Act
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));

        // Assert
        var queue = Assert.IsType<FitzQueueWorkerDefinition>(Assert.Single(fitz.Workers));
        Assert.Equal("queue://app/accounts/*", queue.Route);
        Assert.Equal(typeof(FitzHostedRequest), Assert.Single(queue.ExposedContracts.Keys));
    }

    /// <summary>A deployment can activate one transport kind without repeating request types.</summary>
    [Fact]
    public void ShouldCreateOnlyQueueWorkersGivenMultiTransportHandlerWhenQueueWorkersAreAdded()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(
            Transport<FitzHostedRequest>([RequestTransportId.Callable, RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.AddQueueRoute<FitzHostedRequest>();

        // Assert
        var queue = Assert.IsType<FitzQueueWorkerDefinition>(Assert.Single(fitz.Workers));
        Assert.Equal("queue://app/accounts/*", queue.Route);
        Assert.Equal(typeof(FitzHostedRequest), Assert.Single(queue.ExposedContracts.Keys));
    }

    /// <summary>Transport-specific selectors compose after the first one narrows the default.</summary>
    [Fact]
    public void ShouldCreateSelectedWorkerUnionGivenMultipleTransportSelectorsWhenWorkersAreResolved()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([
            RequestTransportId.Callable, RequestTransportId.Queue, RequestTransportId.Notice
        ]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.AddQueueRoute<FitzHostedRequest>().AddNoticeWorkers();

        // Assert
        Assert.Equal(
            [
                "queue:queue://app/accounts/*",
                new FitzNoticeWorkerDefinition("notice://app/accounts/*").Key
            ],
            fitz.Workers.Select(worker => worker.Key));
    }

    /// <summary>The first resolved worker set is the immutable hosting plan for that deployment.</summary>
    [Fact]
    public void ShouldKeepWorkerSnapshotStableGivenLaterRegistrationsWhenWorkersAreReadAgain()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application);
        _ = fitz.AddQueueRoute<FitzHostedRequest>();

        var first = fitz.Workers;
        _ = application.AddGeneratedHandler(
            new RequestRegistration<FitzOutboundOnlyRequest, FitzOutboundOnlyHandler>());

        // Act
        _ = application.AddGeneratedRequest(Transport<FitzOutboundOnlyRequest>([RequestTransportId.Queue]));

        // Assert
        Assert.Same(first, fitz.Workers);
        var queue = Assert.IsType<FitzQueueWorkerDefinition>(Assert.Single(fitz.Workers));
        Assert.Equal("queue://app/accounts/*", queue.Route);
        Assert.Equal(typeof(FitzHostedRequest), Assert.Single(queue.ExposedContracts.Keys));
    }

    /// <summary>The RPC server must not expose inferred requests that have no selected local handler.</summary>
    [Fact]
    public async Task ShouldExcludeOutboundRequestsGivenNoSelectedHandlerWhenRpcWorkersAreRegistered()
    {
        // Arrange
        var calls = 0;
        var services = new ServiceCollection();
        _ = services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = services.AddSingleton<FitzHostedHandler>();
        _ = services.AddSingleton(new RequestTransportRegistration(typeof(FitzHostedRequest),
            [RequestTransportId.Callable],
            new RequestRouteAttribute("app", "accounts", "*", "hosted"), new DiscriminatorAttribute("test.fitz.hosted"),
            Register));
        _ = services.AddSingleton(new RequestTransportRegistration(typeof(FitzOutboundCallableRequest),
            [RequestTransportId.Callable],
            new RequestRouteAttribute("app", "accounts", "*", "outbound"),
            new DiscriminatorAttribute("test.fitz.outbound-callable"), Register));
        using var provider = services.BuildServiceProvider();
        var server =
            new FitzRpcRequestServer(new InMemoryRpcClient(), provider.GetRequiredService<IServiceScopeFactory>());

        // Act
        await using var workers = await server.RegisterRequestsAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, calls);
        return;

        ValueTask<IAsyncDisposable> Register(IRequestRpcRegistrar registrar, CancellationToken ct)
        {
            calls++;
            return ValueTask.FromResult<IAsyncDisposable>(new NoopAsyncDisposable());
        }
    }

    static RequestTransportRegistration Transport<TRequest>(IEnumerable<RequestTransportId> transports)
        where TRequest : IRequestBase =>
        new(typeof(TRequest), transports, new RequestRouteAttribute("app", "accounts", "*", "run"),
            new DiscriminatorAttribute("test.fitz." + typeof(TRequest).Name));

    sealed class TestTerminalHandler : IQueuedRequestTerminalHandler
    {
        public ValueTask HandleAsync(QueuedRequestFailureContext context, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }

    sealed class CustomCoordinator : IWorkloadCoordinator
    {
        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        ) =>
            Task.CompletedTask;
    }
}
