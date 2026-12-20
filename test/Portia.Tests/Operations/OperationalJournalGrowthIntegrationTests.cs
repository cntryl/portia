using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises retained operational facts, scoped discovery and progress against a real Fitz broker.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed partial class OperationalJournalGrowthIntegrationTests(FitzBrokerFixture broker)
{
    /// <summary>One default pass and later arrivals both commit after the evidence grows beyond one frame.</summary>
    [Fact]
    public async Task ShouldAdvanceHostedProjectorGivenMoreThanAFrameOfEvidence()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        await using var client = await broker.CreateClientAsync();
        var realm = "journal-growth-" + Uuid.CreateVersion4();
        var route = $"kv://{realm}/portia/checkpoints";
        var target = new OperationalTarget("journal-growth", $"stream://{realm}/source/*", OperationalScope.Global);
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueChanged>(1, "value-changed"));
        var events = new FitzEventStore(client.Stream, serializer);
        var identity = new ProjectorIdentity(target.Identity);
        var projections = new GrowthProjectionStore(client.Kv, $"kv://{realm}/portia/projections", identity);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventSerializer>(serializer);
        _ = services.AddSingleton<IProjectionStore>(projections);
        services.AddPortia()
            .AddFitz(client, fitz => fitz.DisableRequestWorkers().UseOperations(route))
            .AddTestProjector<GrowthProjector, IProjectionStore>(identity,
                options => options.PollInterval = TimeSpan.FromMilliseconds(25))
            .AddWorkers();
        await using var provider = services.BuildServiceProvider();
        using var worker = provider.GetServices<IHostedService>().OfType<PortiaWorkloadService>().Single();
        await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(deadline.Token);
        var journal = provider.GetRequiredService<FitzOperationalStore>();
        await AppendAsync(0, 4096);
        var firstTail = await events.GetTailCursorAsync(target.Identity.Pattern, deadline.Token);

        // Act
        await worker.StartAsync(deadline.Token);
        OperationalProcessorState first;
        OperationalProcessorState last;

        try
        {
            first = await WaitForConfirmationAsync(firstTail);
            await AppendAsync(4096, 512);
            var finalTail = await events.GetTailCursorAsync(target.Identity.Pattern, deadline.Token);
            last = await WaitForConfirmationAsync(finalTail);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.Equal(8, first.Attempts.Count);
        Assert.Equal(9, last.Attempts.Count);
        Assert.All(last.Attempts, attempt =>
        {
            Assert.Equal(512, attempt.Sources.Count);
            Assert.Equal(OperationalAttemptOutcomes.Committed, attempt.Outcome);
        });
        Assert.Null(last.Block);
        Assert.Equal(last.Checkpoint, (await projections.LoadCheckpointAsync(target.Identity, ct)).Cursor.Value);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(last, FitzJsonContext.Default.OperationalProcessorState)
            .Length > FitzLimits.MaxFrameSize);
        await using var tx = await client.Kv.BeginAsync(FitzKvCheckpoints.WorkloadRoute(route, target.Identity),
            KvMode.ReadOnly, ct);
        var facts = await new FitzOperationalFacts(tx, FitzOperationalStore.Key(target), client.Config.MaxFrameSize)
            .ReadAsync(ct).ToArrayAsync(ct);
        Assert.Equal(last.Attempts.Count, facts.Length);
        Assert.All(facts, fact => Assert.InRange(fact.PartSize, 1, 512 * 1024));

        async Task AppendAsync(int offset, int count)
        {
            var id = Uuid.CreateVersion4();
            var address = new EventStreamAddress(realm, "source", id.ToString() + new string('a', 180));

            for (var index = 0; index < count; index += 512)
            {
                var changes = Enumerable.Range(index, 512).Select(position =>
                {
                    DomainEvent change = new ValueChanged(offset + position);
                    change.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, (ulong)position + 1,
                        DateTimeOffset.UtcNow));
                    return change;
                }).ToArray();
                await events.AppendAsync(address, (ulong)index, changes, deadline.Token);
            }
        }

        async Task<OperationalProcessorState> WaitForConfirmationAsync(EventCursor cursor)
        {
            while (true)
            {
                if (await journal.ReadAsync(target, deadline.Token) is { } state
                    && (state.Checkpoint == cursor.Value || state.Block is not null))
                {
                    return state;
                }

                await Task.Delay(50, deadline.Token);
            }
        }
    }

    /// <summary>Targets registered through a small client frame still have exact-scope and notification discovery.</summary>
    [Fact]
    public async Task ShouldDiscoverTargetsGivenIndexLargerThanConfiguredFrame()
    {
        // Arrange
        const int frameSize = 8192;
        var ct = TestContext.Current.CancellationToken;
        await using var defaultClient = await broker.CreateClientAsync();
        await using var client = new FitzClient(defaultClient.Config with { MaxFrameSize = frameSize });
        await client.ConnectAsync(ct);
        var tenant = new TenantId("journal-index-" + Uuid.CreateVersion4());
        var scope = OperationalScope.ForTenant(tenant);
        var route = $"kv://{tenant}/portia/checkpoints";
        var store = new FitzOperationalStore(client.Kv, route, [scope, OperationalScope.Global], frameSize: frameSize);
        var targets = Enumerable.Range(0, 48).Select(index => new OperationalTarget(
            $"projector-{index}-" + new string('a', 100), $"stream://{tenant}/source/*", scope)).ToArray();
        var missing = targets[0] with { Processor = "missing" };
        var global = targets[0] with { Scope = OperationalScope.Global };
        var block = new OperationalBlock(Guid.NewGuid(), 1);
        var now = DateTimeOffset.UtcNow;
        var settings = new OperationalProcessingSettings(512, 4096, 3, 1, 1);
        OperationalProcessorState State(OperationalTarget target) =>
            new(target, ProcessorKinds.Projector, Guid.Empty, 1, null, settings, [], null, [], [], [], 0, now);

        foreach (var target in targets)
        {
            var state = State(target) with { Block = target == targets[^1] ? block : null };
            Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        }

        Assert.True(await store.CompareExchangeAsync(State(global), 0, Guid.Empty, ct));
        Assert.False(await store.CompareExchangeAsync(State(targets[^1]), 0, Guid.Empty, ct));
        await using (var competing = await client.Kv.BeginAsync(
                         FitzKvCheckpoints.WorkloadRoute(route, missing.Identity), ct: ct))
        {
            var refusal = await Record.ExceptionAsync(() => store.CompareExchangeAsync(State(missing), 0, Guid.Empty, ct)
                .AsTask());
            Assert.IsType<OperationalJournalWorkloadLockException>(refusal);
        }

        // Act
        var states = await store.ListAsync(scope, ct);

        // Assert
        Assert.True(targets.Sum(target => JsonSerializer.SerializeToUtf8Bytes(target,
            FitzJsonContext.Default.OperationalTarget).Length) > frameSize);
        Assert.Equal(targets.ToHashSet(), states.Select(state => state.Target).ToHashSet());
        Assert.Equal(targets.Length, states.Count);
        Assert.Contains(missing, await store.ListTargetsAsync(scope, ct));
        Assert.Equal(global, Assert.Single(await store.ListAsync(OperationalScope.Global, ct)).Target);
        var health = await ((IOperationalNotificationHealthStore)store).ReadNotificationHealthAsync(scope, ct);
        Assert.Equal(1, health!.Pending);
    }

    /// <summary>The SDK's before-send limit retries with smaller parts in a new fenced transaction.</summary>
    [Fact]
    public async Task ShouldRetryWithSmallerPartsGivenSdkFrameRefusal()
    {
        // Arrange
        const int frameSize = 8192;
        var ct = TestContext.Current.CancellationToken;
        await using var defaultClient = await broker.CreateClientAsync();
        await using var client = new FitzClient(defaultClient.Config with { MaxFrameSize = frameSize });
        await client.ConnectAsync(ct);
        var realm = "fitz-journal-budget-" + Uuid.CreateVersion4();
        var route = $"kv://{realm}/portia/checkpoints";
        var target = new OperationalTarget("budget", $"stream://{realm}/source/*", OperationalScope.Global);
        // An IKvClient caller has no ClientConfig. The actual SDK still rejects the oversized part before sending.
        var store = new FitzOperationalStore(client.Kv, route);
        var now = DateTimeOffset.UtcNow;
        var owner = Guid.NewGuid();
        var attempt = new OperationalAttempt(Guid.NewGuid(), owner, now, null, OperationalAttemptOutcomes.Running,
            null, "next", [], [], new string('a', 24000), new ApplicationTopology([], [], "test"));
        var state = new OperationalProcessorState(target, ProcessorKinds.Reactor, owner, 1, null,
            new OperationalProcessingSettings(512, 4096, 3, 1, 1), [attempt], null, [], [], [], 0, now);

        // Act
        var written = await store.CompareExchangeAsync(state, 0, Guid.Empty, ct);

        // Assert
        Assert.True(written);
        Assert.False(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        Assert.Equal(attempt.Coverage, Assert.Single((await store.ReadAsync(target, ct))!.Attempts).Coverage);
        await using var tx = await client.Kv.BeginAsync(FitzKvCheckpoints.WorkloadRoute(route, target.Identity),
            KvMode.ReadOnly, ct);
        var fact = Assert.Single(await new FitzOperationalFacts(tx, FitzOperationalStore.Key(target), frameSize)
            .ReadAsync(ct).ToArrayAsync(ct));
        Assert.InRange(fact.PartSize, frameSize / 2, frameSize - tx.Route.Length);
        Assert.True(fact.Bytes.Length > 2 * fact.PartSize);
    }

    internal sealed class GrowthProjector : IProjectorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    sealed class GrowthProjectionStore(IKvClient kv, string route, ProjectorIdentity identity)
        : FitzKvProjectionStore(kv, route, identity, KvDurability.Sync);
}
