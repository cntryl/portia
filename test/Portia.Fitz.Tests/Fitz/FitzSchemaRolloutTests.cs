using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises request replay and worker recovery while two event schema versions share Fitz.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzSchemaRolloutTests(FitzBrokerFixture broker)
{
    const string Name = "rolling-schema";
    const string Contract = "test.rolling_value_changed";
    const string InstallmentContract = "test.installment_credit_recorded";

    /// <summary>An old reader defers after a newer fact commits while a compatible host can confirm the exact request.</summary>
    [Fact]
    public async Task ShouldDeferOlderReaderAndConfirmExactRetryGivenMixedAggregateHistory()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var oldConnection = await broker.CreateClientAsync();
        await using var upgradedConnection = await broker.CreateClientAsync();
        var ledger = Uuid.CreateVersion4();
        var stream = InstallmentLedger.StreamFor(ledger);
        var first = new RecordInstallmentCredit(ledger, Uuid.CreateVersion4(), 100);
        var second = new RecordInstallmentCredit(ledger, Uuid.CreateVersion4(), 50);
        var oldCatalog = new DomainEventTypeCatalog().Register<InstallmentCreditRecordedV1>(1, InstallmentContract);
        var upgradedCatalog = new DomainEventTypeCatalog().Register<InstallmentCreditRecordedV1>(1, InstallmentContract)
            .Register<InstallmentCreditRecordedV2>(2, InstallmentContract);
        using var oldHost = BuildAggregateHost(oldConnection, oldCatalog, new InstallmentWriteSchema(VersionTwo: false));
        using var upgradedHost = BuildAggregateHost(upgradedConnection, upgradedCatalog, new InstallmentWriteSchema(VersionTwo: true));
        await oldHost.StartAsync(ct);
        await upgradedHost.StartAsync(ct);
        await using var oldScope = oldHost.Services.CreateAsyncScope();
        await using var upgradedScope = upgradedHost.Services.CreateAsyncScope();
        var oldBus = oldScope.ServiceProvider.GetRequiredService<IRequestBus>();
        var upgradedBus = upgradedScope.ServiceProvider.GetRequiredService<IRequestBus>();
        var reader = upgradedScope.ServiceProvider.GetRequiredService<IDomainEventReader>();

        // Act
        var original = await oldBus.SendAsync(first, RequestActor.System, ct);
        var oldOnlyReplay = await upgradedBus.SendAsync(first, RequestActor.System, ct);
        var earlyHistory = await reader.ReadAsync(stream, ct).ToListAsync(ct);
        var updated = await upgradedBus.SendAsync(second, RequestActor.System, ct);
        var beforeDeferred = await ReadEventIdsAsync();
        var deferred = await oldBus.SendAsync(second, RequestActor.System, ct);
        var afterDeferred = await ReadEventIdsAsync();
        var confirmed = await upgradedBus.SendAsync(second, RequestActor.System, ct);

        // Assert
        Assert.True(original.IsSuccess);
        Assert.Equal(100, original.Value);
        Assert.True(oldOnlyReplay.IsSuccess);
        Assert.Equal(100, oldOnlyReplay.Value);
        Assert.IsType<InstallmentCreditRecordedV1>(Assert.Single(earlyHistory).Event);
        Assert.True(updated.IsSuccess);
        Assert.Equal(150, updated.Value);
        Assert.False(deferred.IsSuccess);
        Assert.Equal(RequestErrorKind.Unavailable, deferred.Error!.Kind);
        Assert.True(deferred.Error.IsTransient);
        Assert.Equal("This host cannot read the event schema required for this request.", deferred.Error.Message);
        Assert.Equal(2, beforeDeferred.Count);
        Assert.Equal(beforeDeferred, afterDeferred);
        Assert.True(confirmed.IsSuccess);
        Assert.Equal(150, confirmed.Value);
        Assert.Equal(beforeDeferred, await ReadEventIdsAsync());
        await EventAssert.StreamAsync(reader, stream,
            [EventAssert.Expect<InstallmentCreditRecordedV1>(fact =>
                fact.OperationId == first.RequestId && fact.AmountCents == 100 && fact.Metadata.AggregateId == ledger &&
                fact.Metadata.AggregateVersion == 1 && fact.Metadata.CorrelationId == first.RequestId),
            EventAssert.Expect<InstallmentCreditRecordedV2>(fact =>
                fact.OperationId == second.RequestId && fact.AmountCents == 50 && fact.Currency == "USD" &&
                fact.Metadata.AggregateId == ledger && fact.Metadata.AggregateVersion == 2 && fact.Metadata.CorrelationId == second.RequestId)], ct);
        await upgradedHost.StopAsync(ct);
        await oldHost.StopAsync(ct);

        ValueTask<List<Uuid>> ReadEventIdsAsync() => reader.ReadAsync(stream, ct)
            .Select(record => record.Event.Metadata.EventId).ToListAsync(ct);
    }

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

    static IHost BuildAggregateHost(FitzClient connection, DomainEventTypeCatalog catalog, InstallmentWriteSchema schema)
    {
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton<IDomainEventSerializer>(TestJson.DomainSerializer(catalog));
        _ = builder.Services.AddSingleton(schema);
        _ = builder.Services.AddPortia().AddFitz(connection, fitz => fitz.DisableRequestWorkers())
            .AddRequestHandler<RecordInstallmentCreditHandler>();
        return builder.Build();
    }

    [Discriminator(InstallmentContract, 1)]
    internal sealed record InstallmentCreditRecordedV1(Uuid OperationId, int AmountCents) : DomainEvent;

    [Discriminator(InstallmentContract, 2)]
    internal sealed record InstallmentCreditRecordedV2(Uuid OperationId, int AmountCents, string Currency) : DomainEvent;

    internal sealed record RecordInstallmentCredit(Uuid LedgerId, Uuid RequestId, int AmountCents) : IRequest<int>, IIdentifiedRequest;

    internal sealed record InstallmentWriteSchema(bool VersionTwo);

    internal sealed class RecordInstallmentCreditHandler(IAggregateExecutor executor, InstallmentWriteSchema schema)
        : IRequestHandler<RecordInstallmentCredit, int>
    {
        public ValueTask<Result<int>> HandleAsync(IRequestContext<RecordInstallmentCredit> context, CancellationToken ct) =>
            executor.ExecuteAsync(new InstallmentLedger(context.Request.LedgerId),
                ledger => AggregateOutcome.CommitOnSuccess(ledger.Record(context.RequestId, context.Request.AmountCents, schema)),
                context, ct);
    }

    sealed class InstallmentLedger : Aggregate
    {
        readonly Dictionary<Uuid, int> _credits = [];

        internal InstallmentLedger(Uuid id) : base(id, StreamFor(id))
        {
            On<InstallmentCreditRecordedV1>(fact => _credits.Add(fact.OperationId, fact.AmountCents));
            On<InstallmentCreditRecordedV2>(fact => _credits.Add(fact.OperationId, fact.AmountCents));
        }

        internal static EventStreamAddress StreamFor(Uuid id) => new("portia-integration", "installment-schema", id.ToString());

        internal Result<int> Record(Uuid operationId, int amount, InstallmentWriteSchema schema)
        {
            if (_credits.TryGetValue(operationId, out var recorded))
                return recorded == amount ? _credits.Values.Sum() : RequestError.Conflict("The installment amount differs.");

            if (_credits.Count == 2)
                return RequestError.Conflict("The two installments are already recorded.");

            RaiseEvent(schema.VersionTwo
                ? new InstallmentCreditRecordedV2(operationId, amount, "USD")
                : new InstallmentCreditRecordedV1(operationId, amount));
            return _credits.Values.Sum();
        }
    }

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
