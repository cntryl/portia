using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Exercises durable catch-up while the ordinary hosted startup path emits installation facts.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzInstallationCatchUpTests(FitzBrokerFixture broker)
{
    const int EventCount = 10_000;
    const string Area = "installation";
    const string ProjectorName = "installation-read-model";
    const string ReactorName = "installation-effects";

    /// <summary>Fresh application workers consume an installation burst without special processor wiring.</summary>
    [Fact]
    public async Task ShouldCatchUpGivenFreshInstallationBurst()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await using var firstClient = await broker.CreateClientAsync();
        await using var secondClient = await broker.CreateClientAsync();
        var installation = new Installation(new TenantId($"install-{Uuid.CreateVersion4()}"));
        var template = EventStreamPattern.ForTenant(Area);
        var source = EventStreamPattern.ForPattern(installation.Tenant.Value, Area);
        var projector = new ProjectorIdentity(ProjectorName, template);
        var projectionIdentity = new CheckpointIdentity(ProjectorName, source);
        var reactorIdentity = new CheckpointIdentity(ReactorName, source);
        using var first = BuildWorker(firstClient);
        using var second = BuildWorker(secondClient);
        var eventStore = first.Services.GetRequiredService<IEventStore>();
        var checkpointStore = new FitzKvCheckpointStore(firstClient.Kv, installation.Checkpoints);
        var projectionStore = new InstallationStore(firstClient.Kv, installation, projector);

        // Act
        var started = Stopwatch.GetTimestamp();
        await Task.WhenAll(first.StartAsync(ct), second.StartAsync(ct));
        var produced = await installation.Emitted.Task.WaitAsync(ct);
        var tail = await eventStore.GetTailCursorAsync(source, ct);
        await WaitForCheckpointsAsync();
        var caughtUp = Stopwatch.GetElapsedTime(started);
        await Task.WhenAll(first.StopAsync(ct), second.StopAsync(ct));

        // Assert
        Assert.NotEqual(EventCursor.Start, tail);
        Assert.Equal(EventCount, installation.Effects);
        var projectionRoute = FitzKvCheckpoints.ProjectionRoute(installation.ReadModels, projectionIdentity);

        foreach (var batch in Enumerable.Range(0, EventCount).Chunk(64))
        {
            await VerifyRecordsAsync(projectionRoute, batch);
            await VerifyRecordsAsync(installation.EffectRoute, batch);
        }

        TestContext.Current.TestOutputHelper!.WriteLine(
            $"Committed {EventCount} source events in {produced.TotalSeconds:F2}s. " +
            $"All checkpoints reached the source tail {caughtUp.TotalSeconds:F2}s after starting both workers.");

        IHost BuildWorker(FitzClient client)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            _ = builder.Services.AddSingleton(installation);
            _ = builder.Services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(installation.Tenant));
            _ = builder.Services.AddSingleton<IKvClient>(client.Kv);
            _ = builder.Services.AddScoped<IInstallationStore>(_ => new InstallationStore(client.Kv, installation, projector));
            _ = builder.Services.AddPortia()
                .AddFitz(client, fitz => fitz.DisableRequestWorkers()
                    .UseFleet(new FleetRunOptions { MembershipSelector = installation.FleetMembers })
                    .UseKvCheckpoints(installation.Checkpoints, KvDurability.Sync))
                .AddEventStreamSource<InstallationFact>(template)
                .AddProjector<InstallationProjector, IInstallationStore>(projector)
                .AddReactor<InstallationReactor>(ReactorName, template)
                .AddBootstrap<InstallBaseline>("install-baseline", WorkloadScope.PerTenant)
                .AddWorkers();
            return builder.Build();
        }

        async Task WaitForCheckpointsAsync()
        {
            while (true)
            {
                var projected = await projectionStore.LoadCheckpointAsync(projectionIdentity, ct);
                var reacted = await checkpointStore.LoadAsync(reactorIdentity, ct);

                if (projected.Cursor == tail && reacted.Cursor == tail)
                    return;

                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            }
        }

        async Task VerifyRecordsAsync(string route, int[] batch)
        {
            var reads = Array.ConvertAll(batch, index => new KvGetBatchRequest(route, BitConverter.GetBytes(index)));
            var records = await firstClient.Kv.GetBatchAsync(reads, ct);
            Assert.Equal(reads.Length, records.Count);
            Assert.All(records, record => Assert.True(record is KvFound found && found.Value.Span.SequenceEqual("applied"u8)));
        }
    }

    [Discriminator("test.installation_fact", 1)]
    internal sealed record InstallationFact(int Index, string Kind) : DomainEvent;

    internal sealed class Installation(TenantId tenant)
    {
        int _effects;

        internal TenantId Tenant => tenant;
        internal TaskCompletionSource<TimeSpan> Emitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string FleetMembers => $"lease://{tenant.Value}/members/*";
        internal string ReadModels => $"kv://{tenant.Value}/installation/read-models";
        internal string Checkpoints => $"kv://{tenant.Value}/installation/checkpoints";
        internal string EffectRoute => $"kv://{tenant.Value}/installation/effects";
        internal int Effects => Volatile.Read(ref _effects);
        internal void RecordEffect() => Interlocked.Increment(ref _effects);
    }

    internal sealed class InstallBaseline(IEventStore events, Installation installation) : IBootstrapHandler
    {
        public async ValueTask<Result> HandleAsync(CancellationToken ct)
        {
            var started = Stopwatch.GetTimestamp();
            await AppendAsync([0], "user", ct);
            await AppendAsync(Enumerable.Range(1, 8).ToArray(), "role", ct);
            await AppendAsync(Enumerable.Range(9, 64).ToArray(), "permission", ct);
            await Parallel.ForEachAsync(Enumerable.Range(73, EventCount - 73).Chunk(128),
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 8 },
                (chunk, token) => AppendAsync(chunk, "baseline-configuration", token));
            _ = installation.Emitted.TrySetResult(Stopwatch.GetElapsedTime(started));
            return Result.Success;
        }

        ValueTask AppendAsync(int[] indices, string kind, CancellationToken ct)
        {
            var id = Uuid.CreateVersion4();
            var stream = new EventStreamAddress(installation.Tenant.Value, Area, id.ToString());
            var records = indices.Select((index, position) =>
                DomainEventSeed.Attach(new InstallationFact(index, kind), id, (ulong)position + 1)).ToArray();
            return events.AppendAsync(stream, 0, records, ct);
        }
    }

    internal interface IInstallationStore
    {
        Task WriteAsync(ProjectionWriteBatch batch, int index, CancellationToken ct);
    }

    internal sealed class InstallationStore(IKvClient client, Installation installation, ProjectorIdentity identity)
        : FitzKvProjectionStore(client, installation.ReadModels, identity, KvDurability.Sync), IInstallationStore
    {
        public Task WriteAsync(ProjectionWriteBatch batch, int index, CancellationToken ct) =>
            GetBatchTransaction(batch).PutAsync(BitConverter.GetBytes(index), "applied"u8.ToArray(), ct);
    }

    internal sealed class InstallationProjector(IInstallationStore store) : IProjectorHandler<InstallationFact>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<InstallationFact> context, CancellationToken ct)
        {
            await store.WriteAsync(context.Batch, context.Trigger.Index, ct);
            return Result.Success;
        }
    }

    internal sealed class InstallationReactor(IKvClient client, Installation installation) : IReactorHandler<InstallationFact>
    {
        public async ValueTask<Result> HandleAsync(IReactorContext<InstallationFact> context, CancellationToken ct)
        {
            await using var transaction = await client.BeginAsync(installation.EffectRoute, KvMode.ReadWrite, ct);
            await transaction.PutAsync(BitConverter.GetBytes(context.Trigger.Index), "applied"u8.ToArray(), ct);
            await transaction.CommitAsync(KvDurability.Sync, ct);
            installation.RecordEffect();
            return Result.Success;
        }
    }
}
