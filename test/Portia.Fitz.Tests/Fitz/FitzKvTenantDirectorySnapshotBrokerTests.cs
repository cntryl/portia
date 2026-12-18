namespace Cntryl.Portia;

/// <summary>Checks tenant snapshot persistence against the broker's KV transactions.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzKvTenantDirectorySnapshotBrokerTests(FitzBrokerFixture broker)
{
    /// <summary>A roster larger than one Fitz frame round-trips through bounded values.</summary>
    [Fact]
    public async Task ShouldRoundTripLargeRosterGivenFrameBoundedSnapshotChunks()
    {
        // Arrange
        await using var client = await broker.CreateClientAsync();
        var route = "kv://portia-integration/tenants/s" + Uuid.CreateVersion4().ToGuid().ToString("N");
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var tenants = Enumerable.Range(0, 50_000)
            .Select(index => new TenantId($"tenant-{index:D8}-abcdefghijklmnop"))
            .ToArray();
        var snapshot = new TenantDirectorySnapshot(new EventCursor("large-roster"), tenants);
        var store = new FitzKvTenantDirectorySnapshotStore(client.Kv, route);

        // Act
        var saved = await store.TrySaveAsync(pattern, null, snapshot, TestContext.Current.CancellationToken);
        var loaded = await store.LoadAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(saved);
        Assert.Equal(snapshot.Cursor, loaded!.Cursor);
        Assert.Equal(tenants, loaded.ActiveTenants);
    }

    /// <summary>A new adapter reads the committed roster, while another pattern stays independent.</summary>
    [Fact]
    public async Task ShouldRoundTripAndIsolateGivenLifecyclePatterns()
    {
        // Arrange
        await using var client = await broker.CreateClientAsync();
        var route = "kv://portia-integration/tenants/s" + Uuid.CreateVersion4().ToGuid().ToString("N");
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var other = EventStreamPattern.ForPattern("global", "tenants", "other");
        var saved = new TenantDirectorySnapshot(new EventCursor("42"), [new TenantId("acme")]);

        // Act
        var writer = new FitzKvTenantDirectorySnapshotStore(client.Kv, route);

        // Assert
        Assert.True(await writer.TrySaveAsync(pattern, null, saved, TestContext.Current.CancellationToken));

        var reader = new FitzKvTenantDirectorySnapshotStore(client.Kv, route);
        var loaded = await reader.LoadAsync(pattern, TestContext.Current.CancellationToken);
        Assert.Equal(saved.Cursor, loaded!.Cursor);
        Assert.Equal(saved.ActiveTenants, loaded.ActiveTenants);
        Assert.Null(await reader.LoadAsync(other, TestContext.Current.CancellationToken));
    }

    /// <summary>A concurrent commit cannot change the roster behind an already loaded cursor.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(128)]
    public async Task ShouldLoadConsistentSnapshotGivenConcurrentRosterReplacement(int replacementCount)
    {
        // Arrange
        const int frameSize = 2048;
        var ct = TestContext.Current.CancellationToken;
        await using var writerClient = await broker.CreateClientAsync();
        await using var readerClient = await broker.CreateClientAsync();
        var route = "kv://portia-integration/tenants/s" + Uuid.CreateVersion4().ToGuid().ToString("N");
        var pattern = EventStreamPattern.ForPattern("global", "tenants", "registry");
        var initial = new TenantDirectorySnapshot(new EventCursor("initial"), Enumerable.Range(0, 128)
            .Select(index => new TenantId($"initial-{index:D8}-abcdefghijklmnop")).ToArray());
        var replacement = new TenantDirectorySnapshot(new EventCursor("replacement"),
            Enumerable.Range(0, replacementCount)
                .Select(index => new TenantId($"updated-{index:D8}-abcdefghijklmnop")).ToArray());
        var writer = new FitzKvTenantDirectorySnapshotStore(writerClient.Kv, route, frameSize);
        var initialSaved = await writer.TrySaveAsync(pattern, null, initial, ct);
        var replacementSaved = false;
        var reader = new FitzKvTenantDirectorySnapshotStore(new AfterFirstReadClient(readerClient.Kv, async () =>
        {
            replacementSaved = await writer.TrySaveAsync(pattern, initial.Cursor, replacement, ct);
        }), route, frameSize);

        // Act
        var loaded = await reader.LoadAsync(pattern, ct);

        // Assert
        Assert.True(initialSaved);
        Assert.True(replacementSaved);
        Assert.NotNull(loaded);
        Assert.Equal(initial.Cursor, loaded.Cursor);
        Assert.Equal(initial.ActiveTenants, loaded.ActiveTenants);
    }

    sealed class AfterFirstReadClient(IKvClient inner, Func<Task> afterRead) : IKvClient
    {
        Func<Task>? _afterRead = afterRead;

        public async Task<IKvTransaction> BeginAsync(
            string route,
            KvMode mode = KvMode.ReadWrite,
            CancellationToken ct = default
        ) => new AfterFirstReadTransaction(await inner.BeginAsync(route, mode, ct), OnReadAsync);

        public async Task<IReadOnlyList<KvGetResult>> GetBatchAsync(
            IReadOnlyList<KvGetBatchRequest> requests,
            CancellationToken ct = default
        )
        {
            var results = await inner.GetBatchAsync(requests, ct);
            await OnReadAsync();
            return results;
        }

        public Task<KvSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();

        Task OnReadAsync() => Interlocked.Exchange(ref _afterRead, null)?.Invoke() ?? Task.CompletedTask;
    }

    sealed class AfterFirstReadTransaction(IKvTransaction inner, Func<Task> afterRead) : IKvTransaction
    {
        public string Route => inner.Route;

        public async Task<KvGetResult> GetAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default)
        {
            var result = await inner.GetAsync(key, ct);
            await afterRead();
            return result;
        }

        public Task<KvScanResult> ScanAsync(KvScanQuery query, CancellationToken ct = default) =>
            inner.ScanAsync(query, ct);

        public Task PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task InsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DeleteAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DeleteRangeAsync(
            ReadOnlyMemory<byte> startKey,
            ReadOnlyMemory<byte> endKey,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task CommitAsync(KvDurability durability, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task RollbackAsync(CancellationToken ct = default) => inner.RollbackAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
