using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises a worker-only drain while two schema versions share a Fitz fleet.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzSchemaRolloutTests(FitzBrokerFixture broker)
{
    const string Name = "rolling-schema";
    const string Contract = "test.rolling_value_changed";

    /// <summary>A compatible owner resumes from the paused worker's checkpoint after a fenced drain.</summary>
    [Fact]
    public async Task ShouldResumeCheckpointGivenNewerSchemaAndWorkerOnlyDrain()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var ct = deadline.Token;
        await using var oldConnection = await broker.CreateClientAsync();
        await using var newConnection = await broker.CreateClientAsync();
        var run = Uuid.CreateVersion4();
        var blocked = new TenantId($"schema-blocked-{run}");
        var healthy = new TenantId($"schema-healthy-{run}");
        var blockedIdentity = new CheckpointIdentity(Name, EventStreamPattern.ForPattern(blocked.Value, Name));
        var blockedOwner = new WorkloadIdentity(Name, blocked);
        var blockedAggregate = Uuid.CreateVersion4();
        var blockedStream = new EventStreamAddress(blocked.Value, Name, blockedAggregate.ToString());
        var healthyIdentity = new CheckpointIdentity(Name, EventStreamPattern.ForPattern(healthy.Value, Name));
        var healthyAggregate = Uuid.CreateVersion4();
        var healthyStream = new EventStreamAddress(healthy.Value, Name, healthyAggregate.ToString());
        var fleet = new FleetRunOptions
        {
            MembershipSelector = $"lease://schema-{run}/workers/*",
            ShardCount = 1,
            ReconciliationInterval = TimeSpan.FromMilliseconds(100)
        };
        string[] workers = ["old", "new"];
        var shard = FitzWorkloadShards.Route(fleet, blockedOwner);
        var assignments = new FleetAssignmentCache();
        var initialOwner = workers.Single(id => assignments.GetAssignments([shard], workers, id).Contains(shard));
        var successor = workers.Single(id => id != initialOwner);
        var oldSerializer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueChanged>(1, Contract));
        var newSerializer = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, Contract).Register<RollingValueChanged>(2, Contract));
        var oldEffects = new ConcurrentQueue<(string Tenant, int Value)>();
        var newEffects = new ConcurrentQueue<(string Tenant, int Value)>();
        using var oldHost = BuildHost(oldConnection, initialOwner, oldSerializer, oldEffects);
        using var newHost = BuildHost(newConnection, successor, newSerializer, newEffects);
        var writer = new FitzEventStore(newConnection.Stream, newSerializer);
        await writer.AppendAsync(blockedStream, 0, [DomainEventSeed.Attach(new ValueChanged(1), blockedAggregate, 1)], ct);
        await oldHost.StartAsync(ct);
        var checkpoint = oldHost.Services.GetRequiredService<IProjectionCheckpointStore>();
        await WaitUntilAsync(async () => await checkpoint.LoadAsync(blockedIdentity, ct) != ProjectionCheckpoint.Start);
        var before = await checkpoint.LoadAsync(blockedIdentity, ct);
        await newHost.StartAsync(ct);

        // Act
        await writer.AppendAsync(blockedStream, 1,
            [DomainEventSeed.Attach(new RollingValueChanged(2, "units"), blockedAggregate, 2)], ct);
        var status = oldHost.Services.GetRequiredService<ProcessorRuntimeStatusRegistry>();
        await WaitUntilAsync(() => ValueTask.FromResult(status.Observe(blockedOwner)?.Phase == "waiting_for_event_schema"));
        var paused = status.Observe(blockedOwner);
        var parked = await checkpoint.LoadAsync(blockedIdentity, ct);
        var healthyBefore = await checkpoint.LoadAsync(healthyIdentity, ct);
        await writer.AppendAsync(healthyStream, 0, [DomainEventSeed.Attach(new ValueChanged(9), healthyAggregate, 1)], ct);
        await WaitUntilAsync(async () => await checkpoint.LoadAsync(healthyIdentity, ct) != healthyBefore);
        var beforeDrain = await checkpoint.LoadAsync(blockedIdentity, ct);
        var successorStartedBeforeDrain = !newEffects.IsEmpty;
        var drain = oldHost.Services.GetRequiredService<PortiaWorkerDrain>();
        await Task.WhenAll(drain.DrainAsync(ct), drain.DrainAsync(ct));
        await WaitUntilAsync(async () => await checkpoint.LoadAsync(blockedIdentity, ct) != before);
        var oldStillOnline = !oldHost.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested;
        await newHost.StopAsync(ct);
        await oldHost.StopAsync(ct);

        // Assert
        Assert.Equal(before, parked);
        Assert.Equal(before, beforeDrain);
        Assert.False(successorStartedBeforeDrain);
        Assert.Equal("waiting_for_event_schema", paused?.Phase);
        Assert.Contains(Contract, paused!.Reason, StringComparison.Ordinal);
        Assert.False(paused.HoldsPermit);
        Assert.Equal([(blocked.Value, 1), (healthy.Value, 9)], oldEffects.ToArray());
        Assert.Equal((blocked.Value, 2), Assert.Single(newEffects));
        Assert.True(oldStillOnline);

        IHost BuildHost(
            FitzClient connection,
            string id,
            IDomainEventSerializer serializer,
            ConcurrentQueue<(string Tenant, int Value)> effects
        )
        {
            var builder = Host.CreateApplicationBuilder();
            _ = builder.Services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(blocked, healthy));
            _ = builder.Services.AddSingleton(serializer);
            _ = builder.Services.AddSingleton(effects);
            _ = builder.Services.AddPortia()
                .AddFitz(connection, fitz => fitz.UseFleet(fleet with { WorkerId = id })
                    .UseKvCheckpoints($"kv://schema-{run}/progress/checkpoints").DisableRequestWorkers())
                .AddReactor<RollingReactor>(Name, EventStreamPattern.ForTenant(Name),
                    options => options.FailureAttemptLimit = 1)
                .AddWorkers();
            return builder.Build();
        }

        async ValueTask WaitUntilAsync(Func<ValueTask<bool>> condition)
        {
            while (!await condition())
                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
        }
    }

    [Discriminator(Contract, 2)]
    internal sealed record RollingValueChanged(int Value, string Unit) : DomainEvent;

    internal sealed class RollingReactor(ConcurrentQueue<(string Tenant, int Value)> effects)
        : IReactorHandler<ValueChanged>, IReactorHandler<RollingValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            effects.Enqueue((context.Source.Stream.Realm, context.Trigger.Value));
            return ValueTask.FromResult(Result.Success);
        }

        public ValueTask<Result> HandleAsync(IReactorContext<RollingValueChanged> context, CancellationToken ct)
        {
            effects.Enqueue((context.Source.Stream.Realm, context.Trigger.Value));
            return ValueTask.FromResult(Result.Success);
        }
    }
}
