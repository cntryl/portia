using System.Security.Claims;
using System.Text.Json;

namespace Cntryl.Portia;

/// <summary>Checks addressing, endpoint selection, and exact request binding for processor status RPC.</summary>
public sealed class ProcessorStatusRpcTests
{
    /// <summary>Membership changes cannot copy the entire shard on every join and departure.</summary>
    [Fact]
    public void ShouldBoundMembershipAllocationGivenLargeShardChurn()
    {
        // Arrange
        var endpoint = new ShardEndpoint("route", "app", 1, static (_, _) => ValueTask.CompletedTask);
        var members = Enumerable.Range(0, 2_000).Select(index => new FitzProcessorStatusRpcRegistration(
            new WorkloadIdentity($"processor-{index}"), endpoint, CancellationToken.None)).ToArray();
        var before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        foreach (var member in members)
            endpoint.Join(member);

        var last = members.Count(endpoint.Leave);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.Equal(1, last);
        Assert.InRange(allocated, 0, 1_000_000);
    }

    /// <summary>An idle shard should release the member set's high-water allocation.</summary>
    [Fact]
    public void ShouldReleaseMemberStorageGivenLastOwnerLeaves()
    {
        // Arrange
        var endpoint = new ShardEndpoint("route", "app", 1, static (_, _) => ValueTask.CompletedTask);
        var owners = Enumerable.Range(0, 2_000).Select(index => new FitzProcessorStatusRpcRegistration(
            new WorkloadIdentity($"processor-{index}"), endpoint, CancellationToken.None)).ToArray();

        foreach (var owner in owners)
            endpoint.Join(owner);

        foreach (var owner in owners.Skip(1))
            _ = endpoint.Leave(owner);

        // Act
        var last = endpoint.Leave(owners[0]);

        // Assert
        Assert.True(last);
        Assert.Equal(0, endpoint.MemberCapacity);
    }

    /// <summary>Owners sharing a shard share withdrawal logic and retain only their individual registration.</summary>
    [Fact]
    public async Task ShouldBoundRegistrationAllocationsGivenManyOwnersOnOneShard()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (services, _) = CountingStatusServices();
        await using var provider = services.BuildServiceProvider();
        await using var rpc = new RetainedRpcClient { AllowWithdrawal = true };
        var catalog = new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>());
        await using var registrar = new FitzProcessorStatusRpcRegistrar(rpc,
            provider.GetRequiredService<IServiceScopeFactory>(), catalog, () => "application");
        var tenant = new TenantId("tenant");
        var identities = Enumerable.Range(0, 2_000).Select(i => new WorkloadIdentity($"processor-{i}", tenant)).ToArray();
        var registrations = new IAsyncDisposable[identities.Length];
        await using var first = await registrar.RegisterAsync(new WorkloadIdentity("first", tenant), ct);
        var before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        for (var i = 0; i < identities.Length; i++)
            registrations[i] = await registrar.RegisterAsync(identities[i], ct);

        // Assert
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        foreach (var registration in registrations)
            await registration.DisposeAsync();

        Assert.InRange(allocated, 0, 1_000_000);
        Assert.Equal(1, rpc.ActivePatterns);
    }

    /// <summary>Shared status contracts do not activate a general RPC listener or its startup requirements.</summary>
    [Fact]
    public void ShouldKeepProcessorStatusSeparateGivenGeneralRequestWorkerSelection()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia();
        ProcessorStatusRegistration.Add(application);

        // Act
        var fitz = new PortiaFitzBuilder(application);

        // Assert
        Assert.Empty(fitz.Workers);
    }

    /// <summary>ApplicationName's mapped fleet and an explicit status namespace use identical addresses.</summary>
    [Fact]
    public void ShouldShareStatusNamespaceGivenApplicationFleetConfiguration()
    {
        // Arrange
        var fleet = new PortiaFitzBuilder(new ServiceCollection().AddPortia());
        _ = fleet.UseFleet(new FleetRunOptions { MembershipSelector = "lease://accounts/portia-members/*" });
        var explicitNamespace = new PortiaFitzBuilder(new ServiceCollection().AddPortia());

        // Act
        _ = explicitNamespace.UseProcessorStatusRpc("accounts");

        // Assert
        Assert.Equal(fleet.ProcessorStatusNamespace, explicitNamespace.ProcessorStatusNamespace);
        Assert.Equal(FitzProcessorStatusRoutes.Route(fleet.ProcessorStatusNamespace, new WorkloadIdentity("balances")),
            FitzProcessorStatusRoutes.Route(explicitNamespace.ProcessorStatusNamespace,
                new WorkloadIdentity("balances")));
    }

    /// <summary>Status routes address the workload's shard: per application and tenant, shared by a tenant's processors.</summary>
    [Fact]
    public void ShouldAddressTenantShardGivenApplicationAndTenantWithUnrestrictedComponentNames()
    {
        // Arrange
        var workload = new WorkloadIdentity("account balances / \u03b1", new TenantId("tenant-a"));

        // Act
        var route = FitzProcessorStatusRoutes.Route("application-a", workload);

        // Assert
        Assert.Equal(route, FitzProcessorStatusRoutes.Route("application-a", workload));
        Assert.Equal(route, FitzProcessorStatusRoutes.Route("application-a",
            new WorkloadIdentity("another processor", workload.Tenant)));
        Assert.NotEqual(route, FitzProcessorStatusRoutes.Route("application-b", workload));
        Assert.NotEqual(route, FitzProcessorStatusRoutes.Route("application-a",
            new WorkloadIdentity(workload.Name, new TenantId("tenant-b"))));
        Assert.DoesNotContain('*', route);
        Assert.DoesNotContain(workload.Name, route, StringComparison.Ordinal);
    }

    /// <summary>The built-in status contract never creates a broad callable listener.</summary>
    [Fact]
    public async Task ShouldLeaveStatusRpcDormantGivenNoWorkloadOwnership()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia();
        ProcessorStatusRegistration.Add(services.AddPortia());
        await using var provider = services.BuildServiceProvider();
        var rpc = new InMemoryRpcClient();
        var catalog = new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>());
        var serializer = new JsonRequestSerializer(provider.GetServices<RequestTransportRegistration>(),
            provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json));
        var server = new FitzRpcRequestServer(rpc, provider.GetRequiredService<IServiceScopeFactory>(), catalog);
        await using var registrations = await server.RegisterRequestsAsync(TestContext.Current.CancellationToken);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer, catalog);

        // Act
        var client = new FitzProcessorStatusClient(sender, () => "application");

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.GetAsync("balances", ct: TestContext.Current.CancellationToken));
    }

    /// <summary>An owned endpoint rejects an invalid identity or a request intended for a different shard.</summary>
    [Theory]
    [InlineData(" ", "tenant-a")]
    [InlineData("balances", "invalid/tenant")]
    [InlineData("balances", "tenant-b")]
    [InlineData("balances", null)]
    public async Task ShouldRejectRequestGivenInvalidOrMisdirectedStatus(string processor, string? tenant)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (services, handler) = CountingStatusServices();
        await using var provider = services.BuildServiceProvider();
        var rpc = new InMemoryRpcClient();
        var catalog = new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>());
        var serializer = provider.GetRequiredService<JsonRequestSerializer>();
        var identity = new WorkloadIdentity("balances", new TenantId("tenant-a"));
        await using var registrar = new FitzProcessorStatusRpcRegistrar(rpc,
            provider.GetRequiredService<IServiceScopeFactory>(), catalog, () => "application");
        await using var registration = await registrar.RegisterAsync(identity, ct);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer, catalog);

        // Act
        var resultOutcome = await sender.SendForResultAsync<GetProcessorStatus, ProcessorStatus>(new GetProcessorStatus(processor, tenant), new RemoteRequestOptions
        {
            RouteValues = FitzProcessorStatusRoutes.Values("application", identity),
            ActorToken = "actor"
        }, ct);

        // Assert
        var result = Assert.IsType<RemoteRequestOutcome<ProcessorStatus>.Completed>(resultOutcome).Result;
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Validation, result.Error.Kind);
        Assert.Equal(0, handler.Calls);
    }

    /// <summary>A stale owner defers to the independently authorized reader without dispatching.</summary>
    /// <param name="cancelOwnership">Whether the endpoint loses ownership through cancellation or disposal.</param>
    /// <param name="actorScope">The scope granted to the caller by the reader's policy.</param>
    [Theory]
    [InlineData(false, "tenant-a")]
    [InlineData(false, "tenant-b")]
    [InlineData(true, "tenant-a")]
    [InlineData(true, "tenant-b")]
    public async Task ShouldDeferToReaderGivenRetainedEndpointWithoutOwnership(bool cancelOwnership, string actorScope)
    {
        // Arrange
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = caller.Token;
        var clock = new ManualTestClock();
        var (ownerServices, ownerHandler) = CountingStatusServices();
        var (readerServices, readerHandler) = CountingStatusServices();
        var readerValidator = new ScopedStatusActorValidator();
        _ = readerServices.AddSingleton<IRequestActorValidator>(readerValidator);
        _ = readerServices.AddSingleton(TestOperationalAuthorizer.Configuration());
        _ = readerServices.AddSingleton<IOperationalAuthorizer, TestOperationalAuthorizer>();
        _ = readerServices.AddPortia().AddGeneratedAuthorizer(
            new RequestAuthorizerRegistration<IProcessorStatusRequest, ProcessorStatusAuthorizer>());
        await using var ownerProvider = ownerServices.BuildServiceProvider();
        await using var readerProvider = readerServices.BuildServiceProvider();
        await using var rpc = new RetainedRpcClient();
        const string application = "application";
        var catalog = new RequestTransportCatalog(ownerProvider.GetServices<RequestTransportRegistration>());
        var serializer = ownerProvider.GetRequiredService<JsonRequestSerializer>();
        var identity = new WorkloadIdentity("balances", new TenantId("tenant-a"));
        var readerRoute = FitzProcessorStatusRoutes.ReaderRoute(application);
        using var ownership = new CancellationTokenSource();
        await using var registrar = new FitzProcessorStatusRpcRegistrar(rpc,
            ownerProvider.GetRequiredService<IServiceScopeFactory>(), catalog, () => application, timeProvider: clock);
        await using var owned = await registrar.RegisterAsync(identity, ownership.Token);
        var server = new FitzRpcRequestServer(rpc, readerProvider.GetRequiredService<IServiceScopeFactory>(), catalog);
        await using var reader = await server.RegisterAsync<GetProcessorStatus, ProcessorStatus>(readerRoute, null, ct);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer, catalog);
        var client = new FitzProcessorStatusClient(sender, () => application, clock);
        var initial = await client.GetAsync(identity.Name, identity.Tenant, actorScope, ct);

        if (cancelOwnership)
            ownership.Cancel();
        else
            await owned.DisposeAsync();

        // Act
        var result = await client.GetAsync(identity.Name, identity.Tenant, actorScope, ct);

        // Assert
        if (actorScope == identity.Tenant?.Value)
        {
            Assert.True(result.IsSuccess);
            Assert.Equal(identity.Name, result.Value.Processor);
            Assert.Equal(actorScope, result.Value.Tenant);
            Assert.Equal(1, readerHandler.Calls);
        }
        else
        {
            Assert.Equal(RequestErrorKind.Forbidden, Assert.IsType<RequestError>(result.Error).Kind);
            Assert.Equal(0, readerHandler.Calls);
        }

        Assert.True(initial.IsSuccess);
        Assert.Equal(1, ownerHandler.Calls);
        Assert.Equal(cancelOwnership ? 0 : 1, rpc.FailedWithdrawals);
        Assert.Equal(2, rpc.ActivePatterns);
        Assert.Equal(actorScope, readerValidator.Token);
        var ownerRoute = FitzProcessorStatusRoutes.Route(application, identity);
        Assert.Equal([ownerRoute, ownerRoute, readerRoute], rpc.Calls.Select(static call => call.Route));
        Assert.Equal(ct, rpc.Calls[^1].Token);
    }

    /// <summary>Only the ownership refusal permits a second status request to the reader.</summary>
    /// <param name="kind">The active owner's request failure.</param>
    [Theory]
    [InlineData(RequestErrorKind.Validation)]
    [InlineData(RequestErrorKind.Forbidden)]
    [InlineData(RequestErrorKind.Unavailable)]
    public async Task ShouldReturnRequestFailureGivenActiveOwner(RequestErrorKind kind)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var expected = new RequestError(kind, "The owner's request failure.", kind == RequestErrorKind.Unavailable);
        var (services, handler) = CountingStatusServices(expected);
        await using var provider = services.BuildServiceProvider();
        await using var rpc = new RetainedRpcClient { AllowWithdrawal = true };
        var catalog = new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>());
        var serializer = provider.GetRequiredService<JsonRequestSerializer>();
        var identity = new WorkloadIdentity("balances");
        await using var registrar = new FitzProcessorStatusRpcRegistrar(rpc,
            provider.GetRequiredService<IServiceScopeFactory>(), catalog, () => "application");
        await using var owned = await registrar.RegisterAsync(identity, ct);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer, catalog);
        var client = new FitzProcessorStatusClient(sender, () => "application");

        // Act
        var result = await client.GetAsync(identity.Name, actorToken: "actor", ct: ct);

        // Assert
        var error = Assert.IsType<RequestError>(result.Error);
        Assert.Equal((expected.Kind, expected.Message, expected.IsTransient), (error.Kind, error.Message, error.IsTransient));
        Assert.Single(rpc.Calls);
        Assert.Equal(1, handler.Calls);
    }

    /// <summary>A failed native withdrawal is retried before reacquiring the same component endpoint.</summary>
    [Fact]
    public async Task ShouldReacquireEndpointGivenFailedNativeWithdrawal()
    {
        // Arrange
        var clock = new ManualTestClock();
        var services = new ServiceCollection();
        var handler = new CountingStatusHandler();
        _ = services.AddSingleton(handler);
        _ = services.AddSingleton<IRequestActorValidator>(new TestRequestActorValidator());
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(
            new RequestRegistration<GetProcessorStatus, CountingStatusHandler, ProcessorStatus>());
        _ = application.AddGeneratedRequest(new RequestTransportRegistration(typeof(GetProcessorStatus),
            [RequestTransportId.Callable], new RequestRouteAttribute("*", "*", "*", "status"),
            new DiscriminatorAttribute("portia.processor_status", 1),
            static (registrar, ct) => registrar.RegisterAsync<GetProcessorStatus, ProcessorStatus>(ct),
            typeof(ProcessorStatus)));
        _ = application.AddJsonContext(static options => new ProcessorStatusJsonContext(options));
        _ = services.AddSingleton(static provider => new JsonRequestSerializer(
            provider.GetServices<RequestTransportRegistration>(),
            provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json)));
        _ = services.AddSingleton<IRequestDeserializer>(static provider =>
            provider.GetRequiredService<JsonRequestSerializer>());
        _ = services.AddSingleton<IRequestOutcomeSerializer>(static provider =>
            provider.GetRequiredService<JsonRequestSerializer>());
        await using var provider = services.BuildServiceProvider();
        await using var rpc = new RetainedRpcClient();
        var catalog = new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>());
        var serializer = provider.GetRequiredService<JsonRequestSerializer>();
        var identity = new WorkloadIdentity("balances");
        await using var registrar = new FitzProcessorStatusRpcRegistrar(rpc,
            provider.GetRequiredService<IServiceScopeFactory>(),
            catalog, () => "application", timeProvider: clock);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer, catalog);
        var client = new FitzProcessorStatusClient(sender, () => "application");

        // Act
        var first = await registrar.RegisterAsync(identity, TestContext.Current.CancellationToken);

        // Assert
        Assert.True((await client.GetAsync(identity.Name, actorToken: "actor", ct: TestContext.Current.CancellationToken)).IsSuccess);
        await first.DisposeAsync();
        Assert.Equal(1, rpc.FailedWithdrawals);
        rpc.AllowWithdrawal = true;

        await using var second = await registrar.RegisterAsync(identity, TestContext.Current.CancellationToken);
        var resumed = await client.GetAsync(identity.Name, actorToken: "actor", ct: TestContext.Current.CancellationToken);

        Assert.True(resumed.IsSuccess);
        Assert.Equal(2, handler.Calls);
    }

    /// <summary>Failed withdrawal retries without reacquisition so an inactive listener cannot keep competing.</summary>
    [Fact]
    public async Task ShouldWithdrawRetainedEndpointGivenWorkloadNotReacquired()
    {
        // Arrange
        var (services, handler) = CountingStatusServices();
        await using var provider = services.BuildServiceProvider();
        await using var rpc = new RetainedRpcClient { AllowWithdrawalAfterFailure = true };
        var catalog = new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>());
        var serializer = provider.GetRequiredService<JsonRequestSerializer>();
        var identity = new WorkloadIdentity("balances");
        await using var registrar = new FitzProcessorStatusRpcRegistrar(rpc,
            provider.GetRequiredService<IServiceScopeFactory>(), catalog, () => "application");
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer, catalog);
        var client = new FitzProcessorStatusClient(sender, () => "application");

        // Act
        var endpoint = await registrar.RegisterAsync(identity, TestContext.Current.CancellationToken);

        // Assert
        Assert.True((await client.GetAsync(identity.Name, actorToken: "actor", ct: TestContext.Current.CancellationToken)).IsSuccess);

        await endpoint.DisposeAsync();
        Assert.Equal(1, rpc.FailedWithdrawals);
        await rpc.Withdrawn.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(0, rpc.ActivePatterns);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await client.GetAsync(identity.Name, actorToken: "actor", ct: TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.Calls);
    }

    /// <summary>Workloads in one shard share one native endpoint, and each still answers only for itself.</summary>
    [Fact]
    public async Task ShouldShareOneEndpointPerShardGivenWorkloadsOfOneTenant()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (services, handler) = CountingStatusServices();
        await using var provider = services.BuildServiceProvider();
        await using var rpc = new RetainedRpcClient { AllowWithdrawal = true };
        var catalog = new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>());
        var serializer = provider.GetRequiredService<JsonRequestSerializer>();
        var tenant = new TenantId("tenant-a");
        var balances = new WorkloadIdentity("balances", tenant);
        await using var registrar = new FitzProcessorStatusRpcRegistrar(rpc,
            provider.GetRequiredService<IServiceScopeFactory>(), catalog, () => "application");
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer, catalog);
        var client = new FitzProcessorStatusClient(sender, () => "application");
        await using var released = await registrar.RegisterAsync(balances, ct);
        await using var ledger = await registrar.RegisterAsync(new WorkloadIdentity("ledger", tenant), ct);
        await released.DisposeAsync();

        // Act
        var activeStatus = await client.GetAsync("ledger", tenant, "actor", ct);
        var releasedStatusOutcome = await sender.SendForResultAsync<GetProcessorStatus, ProcessorStatus>(new GetProcessorStatus(balances.Name, tenant.Value), new RemoteRequestOptions
        {
            RouteValues = FitzProcessorStatusRoutes.Values("application", balances),
            ActorToken = "actor"
        }, ct);

        // Assert
        var releasedStatus = Assert.IsType<RemoteRequestOutcome<ProcessorStatus>.Completed>(releasedStatusOutcome).Result;
        Assert.Equal(1, rpc.ActivePatterns);
        Assert.True(activeStatus.IsSuccess);
        Assert.Equal("ledger", activeStatus.Value.Processor);
        var error = Assert.IsType<RequestError>(releasedStatus.Error);
        Assert.Equal(RequestErrorKind.Unavailable, error.Kind);
        Assert.True(error.IsTransient);
        Assert.Equal(1, handler.Calls);
    }

    /// <summary>Shutdown shares one withdrawal deadline instead of waiting once per retained endpoint.</summary>
    [Fact]
    public async Task ShouldShareOneFinalWithdrawalBudgetGivenRetainedEndpoints()
    {
        // Arrange
        var (services, _) = CountingStatusServices();
        await using var provider = services.BuildServiceProvider();
        var clock = new ManualTestClock();
        var rpc = new BlockedWithdrawalRpcClient();
        var catalog = new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>());
        await using var registrar = new FitzProcessorStatusRpcRegistrar(rpc,
            provider.GetRequiredService<IServiceScopeFactory>(), catalog, () => "application", timeProvider: clock);
        var first = await registrar.RegisterAsync(new WorkloadIdentity("first"), TestContext.Current.CancellationToken);
        var second = await registrar.RegisterAsync(new WorkloadIdentity("second"), TestContext.Current.CancellationToken);
        await first.DisposeAsync();

        // Act
        await second.DisposeAsync();

        // Assert
        Assert.Equal(2, rpc.InitialFailures);
        rpc.BlockWithdrawals = true;

        var shutdown = registrar.DisposeAsync().AsTask();

        try
        {
            await rpc.FirstWithdrawalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(4));
            Assert.False(shutdown.IsCompleted);
            _ = rpc.FailFirstWithdrawal.TrySetResult();
            await rpc.SecondWithdrawalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // The second endpoint started four seconds into the shared five-second budget.
            // Its own attempt deadline would allow another five seconds, so shutdown must
            // instead cancel it when the original budget has only one second left.
            clock.Advance(TimeSpan.FromSeconds(1));
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal(2, rpc.BlockingWithdrawals);
            Assert.True(rpc.SecondWithdrawalCancelled);
        }
        finally
        {
            // Release every fixture gate even if the deadline assertion fails, including
            // when checking a mutation that gives the second endpoint a fresh budget.
            _ = rpc.FailFirstWithdrawal.TrySetResult();
            _ = rpc.ReleaseSecondWithdrawal.TrySetResult();
            clock.Advance(TimeSpan.FromDays(1));
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    static (ServiceCollection Services, CountingStatusHandler Handler) CountingStatusServices(RequestError? failure = null)
    {
        var services = new ServiceCollection();
        var handler = new CountingStatusHandler(failure);
        _ = services.AddSingleton(handler);
        _ = services.AddSingleton<IRequestActorValidator>(new TestRequestActorValidator());
        var application = services.AddPortia();
        _ = application.AddGeneratedHandler(
            new RequestRegistration<GetProcessorStatus, CountingStatusHandler, ProcessorStatus>());
        _ = application.AddGeneratedRequest(new RequestTransportRegistration(typeof(GetProcessorStatus),
            [RequestTransportId.Callable], new RequestRouteAttribute("*", "*", "*", "status"),
            new DiscriminatorAttribute("portia.processor_status", 1),
            static (registrar, ct) => registrar.RegisterAsync<GetProcessorStatus, ProcessorStatus>(ct),
            typeof(ProcessorStatus)));
        _ = application.AddJsonContext(static options => new ProcessorStatusJsonContext(options));
        _ = services.AddSingleton(static provider => new JsonRequestSerializer(
            provider.GetServices<RequestTransportRegistration>(),
            provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json)));
        _ = services.AddSingleton<IRequestDeserializer>(static provider =>
            provider.GetRequiredService<JsonRequestSerializer>());
        _ = services.AddSingleton<IRequestOutcomeSerializer>(static provider =>
            provider.GetRequiredService<JsonRequestSerializer>());
        return (services, handler);
    }

    internal sealed class CountingStatusHandler(RequestError? failure = null) : IRequestHandler<GetProcessorStatus, ProcessorStatus>
    {
        internal int Calls { get; private set; }

        public ValueTask<Result<ProcessorStatus>> HandleAsync(
            IRequestContext<GetProcessorStatus> context,
            CancellationToken ct
        )
        {
            Calls++;

            if (failure is not null)
                return ValueTask.FromResult(Result<ProcessorStatus>.Failure(failure));

            return ValueTask.FromResult(Result<ProcessorStatus>.Success(new ProcessorStatus(context.Request.Processor,
                "projector", context.Request.Tenant, "stream://global/events/*", null,
                new EventStreamProgress(EventCursor.Start, EventCursor.Start, 0, true, DateTimeOffset.UtcNow), null)));
        }
    }

    sealed class ScopedStatusActorValidator : IRequestActorValidator
    {
        internal string? Token { get; private set; }

        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string? token, CancellationToken ct = default)
        {
            Token = token;
            return ValueTask.FromResult(token is null
                ? Result<ClaimsPrincipal>.Failure(RequestError.Unauthorized("Missing credential."))
                : Result<ClaimsPrincipal>.Success(TestOperationalAuthorizer.AdministratorActor(scope: token)));
        }
    }

    sealed class BlockedWithdrawalRpcClient : IRpcClient
    {
        int _initialFailures;
        int _blockingWithdrawals;
        int _secondWithdrawalCancelled;
        internal bool BlockWithdrawals { get; set; }
        internal int InitialFailures => Volatile.Read(ref _initialFailures);
        internal int BlockingWithdrawals => Volatile.Read(ref _blockingWithdrawals);
        internal bool SecondWithdrawalCancelled => Volatile.Read(ref _secondWithdrawalCancelled) != 0;

        internal TaskCompletionSource FirstWithdrawalStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource FailFirstWithdrawal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource SecondWithdrawalStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ReleaseSecondWithdrawal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable RS0026
        public RpcCall CallStreamingAsync(string route, ReadOnlyMemory<byte> body, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public RpcCall CallStreamingAsync(
            string route,
            ReadOnlyMemory<byte> body,
            TimeSpan? timeout,
            CancellationToken ct = default
        ) => throw new NotSupportedException();
#pragma warning restore RS0026

        public Task<RpcWorkerRegistration> RegisterWorkerAsync(
            string pattern,
            Func<RpcRequest, IRpcResponseWriter, CancellationToken, ValueTask> handler,
            RpcWorkerOptions? options = null,
            CancellationToken ct = default
        ) =>
            Task.FromResult(new RpcWorkerRegistration(pattern, async token =>
            {
                if (!BlockWithdrawals)
                {
                    _ = Interlocked.Increment(ref _initialFailures);
                    throw new IOException("Broker unavailable.");
                }

                if (Interlocked.Increment(ref _blockingWithdrawals) == 1)
                {
                    _ = FirstWithdrawalStarted.TrySetResult();
                    await FailFirstWithdrawal.Task.WaitAsync(token);
                    throw new IOException("First final withdrawal failed.");
                }

                _ = SecondWithdrawalStarted.TrySetResult();

                try
                {
                    await ReleaseSecondWithdrawal.Task.WaitAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Volatile.Write(ref _secondWithdrawalCancelled, 1);
                    throw;
                }
            }));
    }

    sealed class RetainedRpcClient : IRpcClient, IAsyncDisposable
    {
        readonly InMemoryRpcClient _inner = new();
        readonly List<RpcWorkerRegistration> _registrations = [];
        readonly HashSet<string> _patterns = [with(StringComparer.Ordinal)];
        internal int FailedWithdrawals { get; private set; }
        internal bool AllowWithdrawal { get; set; }
        internal bool AllowWithdrawalAfterFailure { get; init; }
        internal int ActivePatterns => _patterns.Count;
        internal List<(string Route, CancellationToken Token)> Calls { get; } = [];
        internal TaskCompletionSource Withdrawn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable RS0026
        public RpcCall CallStreamingAsync(string route, ReadOnlyMemory<byte> body, CancellationToken ct = default)
            => CallStreamingAsync(route, body, null, ct);

        public RpcCall CallStreamingAsync(
            string route,
            ReadOnlyMemory<byte> body,
            TimeSpan? timeout,
            CancellationToken ct = default
        )
        {
            Calls.Add((route, ct));
            return _inner.CallStreamingAsync(route, body, timeout, ct);
        }
#pragma warning restore RS0026

        public async Task<RpcWorkerRegistration> RegisterWorkerAsync(
            string pattern,
            Func<RpcRequest, IRpcResponseWriter, CancellationToken, ValueTask> handler,
            RpcWorkerOptions? options = null,
            CancellationToken ct = default
        )
        {
            if (!_patterns.Add(pattern))
                throw new InvalidOperationException("ALREADY_REGISTERED");

            var registration = await _inner.RegisterWorkerAsync(pattern, handler, options, ct);
            _registrations.Add(registration);
            return new RpcWorkerRegistration(pattern, token =>
            {
                if (AllowWithdrawal)
                    return WithdrawAsync(registration, pattern, token);

                FailedWithdrawals++;

                if (AllowWithdrawalAfterFailure)
                    AllowWithdrawal = true;

                return ValueTask.FromException(new IOException("Native withdrawal failed."));
            });
        }

        async ValueTask WithdrawAsync(RpcWorkerRegistration registration, string pattern, CancellationToken ct)
        {
            await registration.UnregisterAsync(ct);
            _ = _patterns.Remove(pattern);
            Withdrawn.TrySetResult();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var registration in _registrations)
                await registration.DisposeAsync();
        }
    }
}
