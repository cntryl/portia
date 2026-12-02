using Cntryl.Fitz.Domains.Kv;
using Cntryl.Portia.Fitz.Testing;

namespace Cntryl.Portia;

/// <summary>Exercises isolated Fitz realms against a real broker.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class FitzTestPoolIntegrationTests(FitzPoolFixture services) : IClassFixture<FitzPoolFixture>
{
    /// <summary>A schedule left by one test cannot survive into the next test's broker.</summary>
    [Fact]
    public async Task ShouldDiscardSchedulesGivenReturnedRealmLease()
    {
        // Arrange
        await using var pool = new FitzTestPool(1, FitzBrokerPoolIntegrationTests.StartBrokerAsync);
        var first = await pool.RentAsync(TestContext.Current.CancellationToken);
        var route = $"schedule://{first.Realm}/tests/work/run";
        _ = await first.Client.Schedule.CreateAsync(route, "*/5 * * * *", ScheduleDeliveryMode.Broadcast,
            ReadOnlyMemory<byte>.Empty, TestContext.Current.CancellationToken);
        var before = await first.Client.Schedule.ListAsync(ct: TestContext.Current.CancellationToken);

        // Act
        await first.DisposeAsync();
        await using var next = await pool.RentAsync(TestContext.Current.CancellationToken);
        var after = await next.Client.Schedule.ListAsync(ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains(before.Entries, entry => entry.Route == route);
        Assert.Empty(after.Entries);
    }

    /// <summary>Parallel leases have distinct realms and disposal removes the leased KV data.</summary>
    [Fact]
    public async Task ShouldIsolateAndCleanRealmsGivenConcurrentLeases()
    {
        // Arrange
        await using var first = await services.Pool.RentAsync(TestContext.Current.CancellationToken);
        await using var second = await services.Pool.RentAsync(TestContext.Current.CancellationToken);
        var realm = first.Realm;
        var route = $"kv://{realm}/tests/items";
        await using (var transaction = await first.Client.Kv.BeginAsync(route, ct: TestContext.Current.CancellationToken))
        {
            await transaction.PutAsync(new byte[] { 1 }, new byte[] { 2 }, TestContext.Current.CancellationToken);
            await transaction.CommitAsync(KvDurability.Sync, TestContext.Current.CancellationToken);
        }

        // Act
        await first.DisposeAsync();
        await using var read = await second.Client.Kv.BeginAsync(route, ct: TestContext.Current.CancellationToken);
        var value = await read.GetAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotEqual(realm, second.Realm);
        Assert.Equal(KvNotFound.Instance, value);
    }

    /// <summary>Parallel clients can use the same logical KV route without sharing data.</summary>
    [Fact]
    public async Task ShouldKeepConcurrentWritesSeparateGivenDistinctRealms()
    {
        // Arrange
        await using var first = await services.Pool.RentAsync(TestContext.Current.CancellationToken);
        await using var second = await services.Pool.RentAsync(TestContext.Current.CancellationToken);

        // Act
        await Task.WhenAll(WriteAsync(first, 1, TestContext.Current.CancellationToken),
            WriteAsync(second, 2, TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(new byte[] { 1 }, await ReadAsync(first, TestContext.Current.CancellationToken));
        Assert.Equal(new byte[] { 2 }, await ReadAsync(second, TestContext.Current.CancellationToken));
    }

    static async Task WriteAsync(FitzTestLease lease, byte value, CancellationToken ct)
    {
        await using var transaction = await lease.Client.Kv.BeginAsync($"kv://{lease.Realm}/tests/items", ct: ct);
        await transaction.PutAsync(new byte[] { 1 }, new byte[] { value }, ct);
        await transaction.CommitAsync(KvDurability.Sync, ct);
    }

    static async Task<byte[]> ReadAsync(FitzTestLease lease, CancellationToken ct)
    {
        await using var transaction = await lease.Client.Kv.BeginAsync($"kv://{lease.Realm}/tests/items", ct: ct);
        var value = await transaction.GetAsync(new byte[] { 1 }, ct);
        return value switch { KvFound found => found.Value.ToArray(), _ => [] };
    }
}

/// <summary>Shares a bounded Fitz pool across this xUnit test class.</summary>
public sealed class FitzPoolFixture : IAsyncLifetime
{
    /// <summary>The bounded pool used by individual tests.</summary>
    public FitzTestPool Pool { get; } = new(2, FitzBrokerPoolIntegrationTests.StartBrokerAsync);

    /// <inheritdoc />
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Pool.DisposeAsync();
}
