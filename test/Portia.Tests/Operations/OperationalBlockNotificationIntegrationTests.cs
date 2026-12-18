using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Qualifies notification leases and journal transactions against the Fitz broker.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class OperationalBlockNotificationIntegrationTests(FitzBrokerFixture broker)
{
    /// <summary>Shared Fitz setup keeps notification dispatch on worker hosts.</summary>
    [Fact]
    public async Task ShouldKeepDispatchWorkerOnlyGivenSharedOperationsConfiguration()
    {
        // Arrange
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://127.0.0.1:4090/ws")));
        var services = new ServiceCollection();
        var application = services.AddPortia().AddFitz(client, fitz => fitz.DisableRequestWorkers()
            .UseOperations("kv://test/state/progress", options =>
                options.BlockNotificationScopes = [OperationalScope.Global]));
        services.AddScoped<IOperationalBlockObserver>(_ => new Observer((_, _) => ValueTask.CompletedTask));
        await using var api = services.BuildServiceProvider();
        var clientDispatchers = api.GetServices<IHostedService>().OfType<FitzBlockNotificationDispatcher>().Count();

        // Act
        application.AddWorkers();

        // Assert
        Assert.Equal(0, clientDispatchers);
        await using var provider = services.BuildServiceProvider();
        Assert.Single(provider.GetServices<IHostedService>().OfType<FitzBlockNotificationDispatcher>());
    }

    /// <summary>A standby waits for ownership and replays a callback interrupted before acknowledgement.</summary>
    [Fact]
    public async Task ShouldReplayUnacknowledgedDeliveryGivenCompetingDispatchers()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var firstClient = await broker.CreateClientAsync();
        await using var secondClient = await broker.CreateClientAsync();
        var (route, state) = BlockedWorkload();
        var options = new OperationalOptions { BlockNotificationScopes = [state.Target.Scope] };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = new ConcurrentQueue<OperationalBlockDeliveryId>();
        await using var activeHost = BuildProvider(firstClient);
        await using var standbyHost = BuildProvider(secondClient);
        var first = activeHost.GetRequiredService<FitzOperationalStore>();
        var second = standbyHost.GetRequiredService<FitzOperationalStore>();
        var dispatcher = activeHost.GetServices<IHostedService>().OfType<FitzBlockNotificationDispatcher>().Single();
        var standby = standbyHost.GetServices<IHostedService>().OfType<FitzBlockNotificationDispatcher>().Single();
        await activeHost.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
        Assert.True(await first.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        OperationalBlockDeliveryId[] whileOwned;
        var independent = state with { Target = state.Target with { RebuildId = "candidate" } };
        await dispatcher.StartAsync(ct);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await standby.DispatchAsync(state.Target, ct);
            whileOwned = deliveries.ToArray();
            Assert.True(await first.CompareExchangeAsync(independent, 0, Guid.Empty, ct));
            await standby.DispatchAsync(independent.Target, ct);
        }
        finally
        {
            await dispatcher.StopAsync(ct);
        }

        // Act
        await standby.DispatchAsync(state.Target, ct);

        // Assert
        var id = Assert.Single(whileOwned);
        Assert.Equal([id, id with { Target = independent.Target }, id], deliveries.ToArray());
        Assert.Equal(0, (await HealthAsync(second, state.Target.Scope, ct))!.Pending);
        Assert.Equal(state.Revision, (await second.ReadAsync(state.Target, ct))!.Revision);

        ServiceProvider BuildProvider(FitzClient client)
        {
            var services = new ServiceCollection();
            services.AddScoped<IOperationalBlockObserver>(_ => new Observer(async (id, token) =>
            {
                deliveries.Enqueue(id);

                if (started.TrySetResult())
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }));
            services.AddPortia().AddFitz(client, fitz => fitz.DisableRequestWorkers()
                .UseOperations(route, configuration => configuration.BlockNotificationScopes = options.BlockNotificationScopes))
                .AddWorkers();
            return services.BuildServiceProvider();
        }
    }

    /// <summary>Contention on the journal resource retries the receipt without repeating the observer.</summary>
    [Fact]
    public async Task ShouldRetryAcknowledgementGivenContendingWorkloadWrite()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        await using var writer = await broker.CreateClientAsync();
        var (route, state) = BlockedWorkload();
        var clock = new ManualTestClock();
        var store = new FitzOperationalStore(client.Kv, route, [state.Target.Scope], clock);
        var calls = 0;
        IKvTransaction? competing = null;
        await using var services = new ServiceCollection().AddScoped<IOperationalBlockObserver>(_ =>
            new Observer(async (_, token) =>
            {
                calls++;
                competing = await writer.Kv.BeginAsync(FitzKvCheckpoints.WorkloadRoute(route, state.Target.Identity),
                    KvMode.ReadWrite, token);
            })).BuildServiceProvider();
        using var dispatcher = new FitzBlockNotificationDispatcher(store, new FitzPartitionLeaseCompetitor(client.Lease),
            services.GetRequiredService<IServiceScopeFactory>(), [state.Target.Scope], clock);
        Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delivery = dispatcher.DispatchAsync(state.Target, stop.Token);

        try
        {
            _ = await clock.WaitForDelayAsync(ct);

            // Act
            await competing!.DisposeAsync();
            competing = null;
            clock.Advance(TimeSpan.FromSeconds(1));
            await delivery;

            // Assert
            Assert.Equal(1, calls);
            Assert.Equal(0, (await HealthAsync(store, state.Target.Scope, ct))!.Pending);
            Assert.Equal(state.Revision, (await store.ReadAsync(state.Target, ct))!.Revision);
        }
        finally
        {
            await stop.CancelAsync();
            await delivery;

            if (competing is not null)
                await competing.DisposeAsync();
        }
    }

    /// <summary>Backfill and a concurrent transition retain per-target order across persisted retries.</summary>
    [Fact]
    public async Task ShouldOrderBackfillAndSupersessionGivenClearRacingWithDispatchAndCallbackRetry()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var firstClient = await broker.CreateClientAsync();
        await using var secondClient = await broker.CreateClientAsync();
        var (route, state) = BlockedWorkload();
        var options = new OperationalOptions { BlockNotificationScopes = [state.Target.Scope] };
        var clock = new ManualTestClock();
        var legacy = new FitzOperationalStore(firstClient.Kv, route);
        var writer = new FitzOperationalStore(firstClient.Kv, route, options.BlockNotificationScopes, clock);
        var reader = new FitzOperationalStore(secondClient.Kv, route, options.BlockNotificationScopes, clock);
        var deliveries = new List<OperationalBlockDeliveryId>();
        var clearances = new List<OperationalBlockClearance>();
        var instances = 0;
        await using var services = new ServiceCollection().AddScoped<IOperationalBlockObserver>(_ =>
        {
            var instance = ++instances;
            return new Observer((id, _) =>
            {
                deliveries.Add(id);
                return instance == 1 ? ValueTask.FromException(new IOException("private callback failure")) : ValueTask.CompletedTask;
            }, clearances.Add);
        }).BuildServiceProvider();
        using var warming = new FitzBlockNotificationDispatcher(reader, new FitzPartitionLeaseCompetitor(secondClient.Lease),
            services.GetRequiredService<IServiceScopeFactory>(), options.BlockNotificationScopes, clock);
        using var standby = new FitzBlockNotificationDispatcher(writer, new FitzPartitionLeaseCompetitor(firstClient.Lease),
            services.GetRequiredService<IServiceScopeFactory>(), options.BlockNotificationScopes, clock);
        Assert.True(await legacy.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        var plan = Guid.NewGuid();
        var repair = new OperationalRepair(Guid.NewGuid(), plan, new ActorAttribution("operator", "test"),
            OperationalRepairStatuses.Failed, clock.GetUtcNow());
        var replacement = state with
        {
            Revision = 2,
            Block = new OperationalBlock(Guid.NewGuid(), 2),
            Attempts = [],
            BlockClearance = new OperationalBlockClearance(OperationalBlockClearanceReason.Superseded, plan),
            Repairs = [repair]
        };
        await Task.WhenAll(warming.DispatchAsync(state.Target, ct), ReplaceAsync());
        await standby.DispatchAsync(state.Target, ct);
        var retrying = await HealthAsync(reader, state.Target.Scope, ct);
        var beforeRetry = await reader.ReadAsync(state.Target, ct);
        clock.Advance(TimeSpan.FromSeconds(1));

        // Act
        await standby.DispatchAsync(state.Target, ct);
        await warming.DispatchAsync(state.Target, ct);
        await standby.DispatchAsync(state.Target, ct);

        // Assert
        var old = state.Block!;
        var original = new OperationalBlockDeliveryId(state.Target, old.AttemptId, old.FailureRevision,
            OperationalBlockEvent.Recorded);
        var next = replacement.Block!;
        Assert.Equal([original, original, original with { Event = OperationalBlockEvent.Cleared },
            new OperationalBlockDeliveryId(state.Target, next.AttemptId, next.FailureRevision, OperationalBlockEvent.Recorded)],
            deliveries);
        Assert.Equal(new OperationalBlockClearance(OperationalBlockClearanceReason.Superseded, plan),
            Assert.Single(clearances));
        Assert.Equal(new OperationalNotificationHealth(3, 1, DateTimeOffset.UnixEpoch), retrying);
        Assert.Equal(new OperationalNotificationHealth(0, 0, null), await HealthAsync(reader, state.Target.Scope, ct));
        var afterRetry = (await reader.ReadAsync(state.Target, ct))!;
        Assert.Equal(replacement.Revision, afterRetry.Revision);
        Assert.Equal(beforeRetry!.Repairs, afterRetry.Repairs);

        async Task ReplaceAsync()
        {
            for (var retry = 0; ; retry++)
            {
                try
                {
                    Assert.True(await writer.CompareExchangeAsync(replacement, state.Revision, state.OwnerSession, ct));
                    return;
                }
                catch (ProjectionConcurrencyException) when (retry < 10)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
                }
            }
        }
    }

    /// <summary>An old delivery claim cannot acknowledge a later ownership epoch.</summary>
    [Fact]
    public async Task ShouldFenceOldAcknowledgementGivenNewLeaseClaim()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var first = await broker.CreateClientAsync();
        await using var second = await broker.CreateClientAsync();
        var (route, state) = BlockedWorkload();
        var options = new OperationalOptions { BlockNotificationScopes = [state.Target.Scope] };
        var original = new FitzOperationalStore(first.Kv, route, options.BlockNotificationScopes);
        var replacement = new FitzOperationalStore(second.Kv, route, options.BlockNotificationScopes);
        var now = DateTimeOffset.UtcNow;
        Assert.True(await original.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        var stale = await ClaimAsync(original, first.Lease);
        var current = await ClaimAsync(replacement, second.Lease);

        // Act
        var acknowledged = await original.SettleAsync(state.Target, stale!, null, ct);

        // Assert
        Assert.False(acknowledged);
        Assert.NotEqual(stale!.Delivery.Claim, current!.Delivery.Claim);
        Assert.Equal(stale.Delivery.Notice, current.Delivery.Notice);
        Assert.True(await replacement.SettleAsync(state.Target, current, null, ct));
        Assert.Equal(0, (await HealthAsync(replacement, state.Target.Scope, ct))!.Pending);

        Task<FitzBlockClaim?> ClaimAsync(FitzOperationalStore store, ILeaseClient leases) =>
            leases.WithLeaseAsync(store.DeliveryLease(state.Target), TimeSpan.FromSeconds(5),
                token => store.ClaimAsync(state.Target, now, token), ct: ct);
    }

    static (string Route, OperationalProcessorState State) BlockedWorkload()
    {
        var realm = "notification-test-" + Guid.NewGuid().ToString("N");
        var target = new OperationalTarget("reactor", $"stream://{realm}/events/*", OperationalScope.Global);
        var block = new OperationalBlock(Guid.NewGuid(), 1);
        return ($"kv://{realm}/portia/checkpoints", new OperationalProcessorState(target, "reactor", Guid.NewGuid(), 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [], block, [], [], [], 1, DateTimeOffset.UnixEpoch));
    }

    static ValueTask<OperationalNotificationHealth?> HealthAsync(
        IOperationalNotificationHealthStore store,
        OperationalScope scope,
        CancellationToken ct
    ) =>
        store.ReadNotificationHealthAsync(scope, ct);

    sealed class Observer(
        Func<OperationalBlockDeliveryId, CancellationToken, ValueTask> handle,
        Action<OperationalBlockClearance>? onClearance = null) : IOperationalBlockObserver
    {
        public ValueTask BlockRecordedAsync(OperationalBlockNotice notice, CancellationToken ct) =>
            handle(notice.DeliveryId(OperationalBlockEvent.Recorded), ct);

        public ValueTask BlockClearedAsync(
            OperationalBlockNotice notice,
            OperationalBlockClearance clearance,
            CancellationToken ct
        )
        {
            onClearance?.Invoke(clearance);
            return handle(notice.DeliveryId(OperationalBlockEvent.Cleared), ct);
        }
    }
}
