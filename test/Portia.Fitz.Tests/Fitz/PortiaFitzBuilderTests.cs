using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Verifies deployment-level Fitz listener discovery from selected request handlers.</summary>
public sealed class PortiaFitzBuilderTests
{
    /// <summary>Fitz composition keeps native notices separate from the request worker surface.</summary>
    [Fact]
    public void ShouldOmitRequestNoticeTransportGivenFitzComposition()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia().AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")));

        // Assert
        Assert.DoesNotContain(services, entry => entry.ServiceType.Name == "INoticeRequestSender");
        Assert.Null(typeof(PortiaFitzBuilder).GetMethod("AddNoticeWorkers"));
    }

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

    /// <summary>Queue startup checks the configured deserializer's selected transport contract.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task ShouldRequireSelectedContractGivenConfiguredQueueJsonDeserializer(int? jsonVersion, bool supported)
    {
        // Arrange
        var services = new ServiceCollection();
        var contract = Transport<FitzHostedRequest>([RequestTransportId.Queue]);
        RequestTransportRegistration[] registrations = jsonVersion is { } version
            ? [new(typeof(FitzHostedRequest), contract.Transports, contract.Route,
                new DiscriminatorAttribute(contract.Discriminator.Name, version))]
            : [];
        _ = services.AddSingleton<IRequestDeserializer>(new JsonRequestSerializer(registrations, TestJson.Options()));
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        var application = services.AddPortia()
            .AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>())
            .AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated)
            .AddGeneratedRequest(contract);
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")),
            fitz => _ = fitz.AddQueueRoute<FitzHostedRequest>()).AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().OfType<FitzApplicationWorkers>().Single();

        // Act
        var error = await Record.ExceptionAsync(() => worker.StartingAsync(TestContext.Current.CancellationToken));

        // Assert
        if (supported)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.Contains(contract.Discriminator.Name, Assert.IsType<InvalidOperationException>(error).Message,
                StringComparison.Ordinal);
        }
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
        _ = application.AddGeneratedRequest(CallableTransport<FitzHostedRequest>());
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")),
            fitz => _ = fitz.AddRpcRoute<FitzHostedRequest>()).AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var lifecycle = (IHostedLifecycleService)provider.GetServices<IHostedService>()
            .Single(service => service is FitzApplicationWorkers);

        // Act
        var failure = await Record.ExceptionAsync(() => lifecycle.StartingAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(failure);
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
    public void ShouldIdentifyMissingScheduleHandlersGivenQueueAndScheduleSelectorsWhenWorkersAreResolved()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.AddQueueRoute<FitzHostedRequest>().AddScheduledWorkers();

        // Assert
        var error = Assert.Throws<InvalidOperationException>(() => _ = fitz.Workers);

        Assert.Contains("AddScheduledWorkers()", error.Message, StringComparison.Ordinal);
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
            Transport<FitzHostedRequest>([RequestTransportId.Schedule, RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.UseFleet(new FleetRunOptions { MembershipSelector = "lease://app/members/*" });

        // Assert
        Assert.IsType<FitzScheduleWorkerDefinition>(Assert.Single(fitz.Workers));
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

    /// <summary>Re-enabling request workers starts with a fresh selection of RPC routes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldForgetSelectedRpcRoutesGivenWorkersAreDisabledAndEnabledAgain(bool selectReplacement)
    {
        // Arrange
        var application = new ServiceCollection().AddPortia()
            .AddRequestHandler<NoWorkerRegisteredPingHandler>()
            .AddRequestHandler<RpcChangeValueHandler>();
        var fitz = new PortiaFitzBuilder(application).AddRpcRoute<NoWorkerRegisteredPing>();

        // Act
        _ = fitz.DisableRequestWorkers();
        _ = selectReplacement ? fitz.AddRpcRoute<RpcChangeValue>() : fitz.AddRequestWorkers();
        var workers = fitz.Workers;

        // Assert
        Assert.Equal<Type>(selectReplacement ? [typeof(RpcChangeValue)] : [],
            workers.OfType<FitzRpcWorkerDefinition>().SelectMany(worker => worker.RequestTypes));
    }

    /// <summary>A callable handler is available locally until the deployment selects its RPC route.</summary>
    [Fact]
    public void ShouldSkipRpcWorkerGivenCallableHandlerWithoutRouteExposure()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedRequest(Transport<FitzHostedRequest>([RequestTransportId.Callable]));
        var fitz = new PortiaFitzBuilder(application).AddRequestWorkers();

        // Act
        var workers = fitz.Workers;

        // Assert
        Assert.Empty(workers);
    }

    /// <summary>Explicit exposure requires a local handler and a generated registration.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRejectRpcRouteGivenIncompleteContract(bool hasHandler)
    {
        // Arrange
        var application = new ServiceCollection().AddPortia();
        _ = application.AddGeneratedRequest(hasHandler
            ? Transport<FitzHostedRequest>([RequestTransportId.Callable])
            : CallableTransport<FitzHostedRequest>());

        if (hasHandler)
            _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());

        var fitz = new PortiaFitzBuilder(application).AddRpcRoute<FitzHostedRequest>();

        // Act
        var failure = Record.Exception(() => _ = fitz.Workers);

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("AddRpcRoute", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(FitzHostedRequest), error.Message, StringComparison.Ordinal);
    }

    /// <summary>RPC startup requires an actor policy for the exact selected contract.</summary>
    [Fact]
    public async Task ShouldRejectRpcStartupGivenNoActorPolicy()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>());
        _ = application.AddGeneratedRequest(CallableTransport<FitzHostedRequest>());
        _ = application.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")),
            fitz => _ = fitz.AddRpcRoute<FitzHostedRequest>()).AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var lifecycle = (IHostedLifecycleService)provider.GetServices<IHostedService>()
            .Single(service => service is FitzApplicationWorkers);

        // Act
        var failure = await Record.ExceptionAsync(() => lifecycle.StartingAsync(TestContext.Current.CancellationToken));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("rpc://app/accounts/*/run", error.Message, StringComparison.Ordinal);
        Assert.Contains("composed actor policy", error.Message, StringComparison.Ordinal);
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
        _ = application.AddGeneratedRequest(CallableTransport<FitzHostedRequest>(
            RequestTransportId.Queue, RequestTransportId.Schedule));
        _ = application.AddGeneratedRequest(Transport<FitzOutboundOnlyRequest>([RequestTransportId.Queue]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.AddRequestWorkers().AddRequestWorkers().AddQueueRoute<FitzHostedRequest>()
            .AddRpcRoute<FitzHostedRequest>().AddRpcRoute<FitzHostedRequest>();

        // Assert
        Assert.Equal(
            [
                "rpc:",
                "queue:queue://app/accounts/*",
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
            RequestTransportId.Callable, RequestTransportId.Queue, RequestTransportId.Schedule
        ]));
        var fitz = new PortiaFitzBuilder(application);

        // Act
        _ = fitz.AddQueueRoute<FitzHostedRequest>().AddScheduledWorkers();

        // Assert
        Assert.Equal(
            [
                "queue:queue://app/accounts/*",
                new FitzScheduleWorkerDefinition("schedule://app/accounts/*/run").Key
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

    /// <summary>Batch registration completes preflight for the exact selection before opening any route.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRegisterOnlySelectedRequestsGivenCallableDescriptors(bool includeOutbound)
    {
        // Arrange
        var calls = new List<Type>();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        var application = services.AddPortia()
            .ConfigureJson(options => options.TypeInfoResolver = TestJson.Options().TypeInfoResolver)
            .AddGeneratedHandler(new RequestRegistration<FitzHostedRequest, FitzHostedHandler>())
            .AddGeneratedHandler(new RequestRegistration<FitzOutboundOnlyRequest, FitzOutboundOnlyHandler>())
            .AddRequestActorPolicy<FitzHostedRequest>(RequestActorPolicy.Public)
            .AddRequestActorPolicy<FitzOutboundOnlyRequest>(RequestActorPolicy.Public)
            .AddGeneratedRequest(new RequestTransportRegistration(typeof(FitzHostedRequest),
                [RequestTransportId.Callable], new RequestRouteAttribute("app", "accounts", "*", "hosted"),
                new DiscriminatorAttribute("test.fitz.hosted"), (_, _) => Register(typeof(FitzHostedRequest))))
            .AddGeneratedRequest(new RequestTransportRegistration(typeof(FitzOutboundOnlyRequest),
                [RequestTransportId.Callable], new RequestRouteAttribute("app", "accounts", "*", "outbound"),
                new DiscriminatorAttribute("test.fitz.outbound-callable"), (_, _) => Register(typeof(FitzOutboundOnlyRequest))))
            .AddGeneratedRequest(CallableTransport<FitzOutboundCallableRequest>());
        _ = new PortiaFitzBuilder(application).AddRequestWorkers();
        Type[] requests = includeOutbound
            ? [typeof(FitzHostedRequest), typeof(FitzOutboundCallableRequest)]
            : [typeof(FitzHostedRequest)];
        using var provider = services.BuildServiceProvider();
        var server =
            new FitzRpcRequestServer(new InMemoryRpcClient(), provider.GetRequiredService<IServiceScopeFactory>());

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var workers = await server.RegisterRequestsAsync(requests, TestContext.Current.CancellationToken);
        });

        // Assert
        if (includeOutbound)
        {
            var error = Assert.IsType<InvalidOperationException>(failure);
            Assert.Contains(nameof(FitzOutboundCallableRequest), error.Message, StringComparison.Ordinal);
            Assert.Empty(calls);
        }
        else
        {
            Assert.Null(failure);
            Assert.Equal(typeof(FitzHostedRequest), Assert.Single(calls));
        }

        return;

        ValueTask<IAsyncDisposable> Register(Type request)
        {
            calls.Add(request);
            return ValueTask.FromResult<IAsyncDisposable>(new NoopAsyncDisposable());
        }
    }

    static RequestTransportRegistration CallableTransport<TRequest>(params RequestTransportId[] transports)
        where TRequest : IRequest =>
        new(typeof(TRequest), [RequestTransportId.Callable, .. transports],
            new RequestRouteAttribute("app", "accounts", "*", "run"),
            new DiscriminatorAttribute("test.fitz." + typeof(TRequest).Name),
            (registrar, ct) => registrar.RegisterAsync<TRequest>(ct));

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
