namespace Cntryl.Portia;

/// <summary>Idle realm and area reads validate a cursor's position once, not on every empty read.</summary>
public sealed class FitzEventStoreIdleReadTests
{
    /// <summary>A position already proven to be within the source is not probed again when the read is empty.</summary>
    [Fact]
    public async Task ShouldReadOnceGivenEmptyReadAtAlreadyVerifiedPosition()
    {
        // Arrange
        var client = new AreaClient(head: 3);
        var store = new FitzEventStore(client, new UnusedSerializer());
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var cursor = FitzEventCursor.Encode(pattern.ToString(), 3);
        _ = await store.ReadAsync(pattern, cursor, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        var readsAfterFirst = client.Reads.Count;

        // Act
        var records = await store.ReadAsync(pattern, cursor, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(records);
        Assert.Equal(3, readsAfterFirst);
        Assert.Equal(readsAfterFirst + 1, client.Reads.Count);
    }

    /// <summary>A position beyond the source is still rejected on every read.</summary>
    [Fact]
    public async Task ShouldRejectEveryReadGivenPositionBeyondTail()
    {
        // Arrange
        var client = new AreaClient(head: 3);
        var store = new FitzEventStore(client, new UnusedSerializer());
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var cursor = FitzEventCursor.Encode(pattern.ToString(), 9);
        _ = await Record.ExceptionAsync(async () => await store.ReadAsync(pattern, cursor,
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));

        // Act
        var error = await Record.ExceptionAsync(async () => await store.ReadAsync(pattern, cursor,
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
    }

    // An area whose records end at head - 1: reads at or past the head are empty and caught up, and a
    // read just below it returns that last record, as the broker does.
    sealed class AreaClient(ulong head) : IStreamClient
    {
        public List<ulong> Reads { get; } = [];

        public IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            Reads.Add(startOffset);
            var items = startOffset < head
                ? new[]
                {
                    new StreamReadItem("stream://tenant/orders/one", StreamReadItemKind.Event,
                        new StreamRecord("stream://tenant/orders/one", head - 1, head - 1, head - 1, null,
                            new byte[] { 255 }, null, 0))
                }
                : [];
            return new[] { new StreamReadBatch(items, startOffset, items.Length == 0 ? startOffset : head, true) }
                .ToAsyncEnumerable();
        }

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            Task.FromResult(new StreamMetadata(0, 0, 0)
            {
                Scope = StreamMetadataScope.Unknown,
                IsSupported = false
            });

        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    sealed class UnusedSerializer : IDomainEventSerializer
    {
        public ReadOnlyMemory<byte> Serialize(DomainEvent ev) =>
            throw new InvalidOperationException("An idle read must not serialize events.");

        public DomainEvent Deserialize(ReadOnlyMemory<byte> data) =>
            throw new InvalidOperationException("An idle read must not deserialize events.");
    }
}
