using System.Text;

namespace Cntryl.Portia;

/// <summary>Checks the test transaction's view of a bounded page.</summary>
public sealed class FakeKvTransactionTests
{
    /// <summary>Only the requested page needs encoded keys, even with staged changes.</summary>
    [Fact]
    public async Task ShouldMaterializeOnlyPageGivenStagedChanges()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();

        for (var index = 0; index < 4096; index++)
            client.Committed.Add($"key-{index:D5}", [1]);

        await using var transaction = await client.BeginAsync("kv://test/state/orders", ct: ct);
        await transaction.DeleteAsync("key-00000"u8.ToArray(), ct);
        await transaction.PutAsync("key-00001"u8.ToArray(), new byte[] { 2 }, ct);
        var query = new KvScanQuery(null, null, 1);

        // Act
        var before = GC.GetAllocatedBytesForCurrentThread();
        var page = await transaction.ScanAsync(query, ct);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        var pair = Assert.Single(page.Pairs);
        Assert.Equal("key-00001", Encoding.UTF8.GetString(pair.Key.Span));
        Assert.Equal(new byte[] { 2 }, pair.Value.ToArray());
        Assert.True(page.HasMore);
        Assert.True(allocated < 4096 * 48, $"A one-item scan allocated {allocated:N0} bytes.");
    }
}
