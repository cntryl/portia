using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>A worker that gets a shard from Fitz starts the processors with new events first.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class RecentWorkBrokerTests(FitzBrokerFixture broker)
{
    const int Processors = 40;

    /// <summary>The event was committed before any worker ran, so no notification could announce it.</summary>
    [Fact]
    public async Task ShouldStartItsReactorFirstGivenAnEventCommittedBeforeTheWorker()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var client = await broker.CreateClientAsync();
        var tenant = new TenantId("recent-" + Uuid.CreateVersion4());
        var streams = new RealmReads(client.Stream, $"stream://{tenant}/*/*");
        var store = new FitzEventStore(streams, TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed")));
        var id = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress(tenant.Value, Area(Processors - 1), id.ToString()), 0,
            [DomainEventSeed.Attach(new ValueChanged(7), id, 1)], ct);
        var checkpoints = new StartOrder(streams.Finished);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IEventStore>(store);
        _ = services.AddSingleton<IProjectionCheckpointStore>(checkpoints);
        _ = services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory([tenant]));
        var portia = services.AddPortia().AddFitz(client, fitz => fitz
            .DisableRequestWorkers().UseFleet(new FleetRunOptions { MembershipSelector = $"lease://{tenant}/portia-members/*" }));

        AddReactors<First>(portia, 0);
        _ = portia.AddWorkers(options => options.MaxConcurrentPasses = 1);
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
        using var worker = provider.GetServices<IHostedService>().OfType<PortiaWorkloadService>().Single();

        // Act
        await worker.StartAsync(ct);
        string[] order;

        try
        {
            order = await checkpoints.UntilStartedAsync(Processors, ct);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        // Assert
        Assert.Equal(Processors, order.Length);
        Assert.InRange(Array.IndexOf(order, Area(Processors - 1)), 0, 5);
    }

    static string Area(int index) => $"work-{index:00}";

    // Each processor needs its own component type.
    static void AddReactors<T>(PortiaBuilder portia, int index)
    {
        if (index == Processors)
            return;

        ReactorDispatch<IdleReactor<T>>.Register(static (_, _, _) => ValueTask.FromResult(Result.Success), false);
        _ = portia.AddReactor<IdleReactor<T>>(Area(index), EventStreamPattern.ForTenant(Area(index)));
        AddReactors<Next<T>>(portia, index + 1);
    }

    sealed class First;

    sealed class Next<T>;

    sealed class IdleReactor<T> : IReactor;

    // Records which processor starts next, and holds the first one until the shard knows its newest events.
    sealed class StartOrder(Task ready) : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        readonly ConcurrentQueue<string> _names = new();
        readonly ConcurrentDictionary<CheckpointIdentity, ProjectionCheckpoint> _saved = new();

        public async ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
        {
            if (_saved.TryGetValue(identity, out var saved))
                return saved;

            if (!_names.Contains(identity.ComponentName))
                _names.Enqueue(identity.ComponentName);

            await ready.WaitAsync(ct);
            await Task.Delay(TimeSpan.FromMilliseconds(5), ct);
            return ProjectionCheckpoint.Start;
        }

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            _saved[identity] = checkpoint;
            return ValueTask.CompletedTask;
        }

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        ) => SaveAsync(identity, checkpoint, ct);

        internal async Task<string[]> UntilStartedAsync(int count, CancellationToken ct)
        {
            while (_names.Count < count)
                await Task.Delay(5, ct);

            return [.. _names];
        }
    }

    // Reports when the shard has read the end of its tenant's realm. No processor reads the whole realm.
    sealed class RealmReads(IStreamClient inner, string realm) : IStreamClient
    {
        readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Finished => _finished.Task;

        public async IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            await foreach (var page in inner.ReadAsync(route, startOffset, mode, options, ct))
            {
                if (route == realm)
                    _ = _finished.TrySetResult();

                yield return page;
            }
        }

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) => inner.MetadataAsync(route, ct);

        public Task<IStreamSession> BeginAsync(string route, ReadOnlyMemory<byte>? ingestMetadata = null, CancellationToken ct = default) =>
            inner.BeginAsync(route, ingestMetadata, ct);

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) => inner.PeekAsync(route, ct);

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) => inner.SubscribeAsync(pattern, ct);
    }
}
