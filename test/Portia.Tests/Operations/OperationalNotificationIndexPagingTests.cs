namespace Cntryl.Portia;

/// <summary>Fitz notification discovery reads a bounded slice of the operational target index.</summary>
public sealed class OperationalNotificationIndexPagingTests
{
    /// <summary>A discovery page reads only its requested targets from a large index.</summary>
    [Fact]
    public async Task ShouldReadBoundedTargetPageGivenLargeOperationalIndex()
    {
        // Arrange
        const int targetCount = 120;
        const int pageSize = 16;
        var ct = TestContext.Current.CancellationToken;
        var scope = OperationalScope.Global;
        var kv = new FakeKvClient();
        var store = new FitzOperationalStore(kv, "kv://page-test/portia/checkpoints", [scope]);

        foreach (var index in Enumerable.Range(0, targetCount))
        {
            var target = new OperationalTarget($"reactor-{index:D3}", $"stream://page-{index}/events/*", scope);
            var state = new OperationalProcessorState(target, "reactor", Guid.NewGuid(), 1, null,
                new OperationalProcessingSettings(1, 1, 1, 1, 1), [], null, [], [], [], 0,
                DateTimeOffset.UnixEpoch);
            Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        }

        var reads = 0;
        kv.OnGet = () =>
        {
            _ = Interlocked.Increment(ref reads);
            return null;
        };

        // Act
        var page = await store.ListTargetPageAsync(scope, null, pageSize, ct);
        var firstPageReads = Volatile.Read(ref reads);
        var observed = page.Targets.Select(entry => entry.Target).ToHashSet();
        var cursor = page.Targets[^1].Cursor;
        var duplicateFound = false;
        var additionalPages = 0;

        while (page.HasMore && additionalPages < (targetCount + pageSize - 1) / pageSize + 1)
        {
            page = await store.ListTargetPageAsync(scope, cursor, pageSize, ct);
            additionalPages++;

            foreach (var entry in page.Targets)
                duplicateFound |= !observed.Add(entry.Target);

            if (page.Targets.Length > 0)
                cursor = page.Targets[^1].Cursor;
        }

        // Assert
        Assert.Equal(targetCount, page.IndexCount);
        Assert.Equal(targetCount, observed.Count);
        Assert.False(page.HasMore);
        Assert.False(duplicateFound);
        Assert.InRange(firstPageReads, 1, pageSize + 4);
    }

    /// <summary>The index page cannot be configured above its fixed memory budget.</summary>
    [Fact]
    public async Task ShouldRejectOversizedTargetPageGivenFixedMemoryBudget()
    {
        // Arrange
        var store = new FitzOperationalStore(new FakeKvClient(), "kv://page-limit/portia/checkpoints");
        var ct = TestContext.Current.CancellationToken;

        // Act
        var error = await Record.ExceptionAsync(() =>
            store.ListTargetPageAsync(OperationalScope.Global, null, 129, ct).AsTask());

        // Assert
        Assert.Equal(nameof(ArgumentOutOfRangeException), error?.GetType().Name);
        Assert.Equal("pageSize", Assert.IsType<ArgumentOutOfRangeException>(error).ParamName);
    }
}
