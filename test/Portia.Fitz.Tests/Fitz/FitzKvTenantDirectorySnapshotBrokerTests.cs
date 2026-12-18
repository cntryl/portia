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
}
