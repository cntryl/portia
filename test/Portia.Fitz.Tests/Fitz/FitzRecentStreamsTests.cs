namespace Cntryl.Portia;

/// <summary>Naming the streams with a realm's newest events without reading the rest of it.</summary>
public sealed class FitzRecentStreamsTests
{
    /// <summary>Only the end of a long realm is read, page by page, and the newest event comes first.</summary>
    [Fact]
    public async Task ShouldReadOnlyTheEndNewestFirstGivenALongRealm()
    {
        // Arrange
        var client = new RealmClient(events: 1_000, pageSize: 2);

        // Act
        var recent = await ReadAsync(client, 0);

        // Assert
        Assert.Equal([999UL, 998UL, 997UL, 996UL, 995UL], recent.Items.Select(item => item.CommittedAt));
        Assert.Equal(new EventStreamAddress("tenant", "orders", "999"), recent.Items[0].Stream);
        Assert.Equal(1_000UL, recent.Position);
        Assert.Equal([995UL, 997UL, 999UL], client.Reads);
    }

    /// <summary>A later read covers only what was committed since the last one.</summary>
    [Fact]
    public async Task ShouldReadOnlyNewEventsGivenAnEarlierPosition()
    {
        // Arrange
        var client = new RealmClient(events: 12, pageSize: 100);

        // Act
        var recent = await ReadAsync(client, 10);

        // Assert
        Assert.Equal([11UL, 10UL], recent.Items.Select(item => item.CommittedAt));
        Assert.Equal([10UL], client.Reads);
    }

    /// <summary>Nothing is read when the realm is empty, has not changed, or its end is unknown.</summary>
    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(12, 12, true)]
    [InlineData(12, 0, false)]
    public async Task ShouldReadNothingGivenNoKnownNewEvents(int events, ulong after, bool supported)
    {
        // Arrange
        var client = new RealmClient(events, pageSize: 100, supported);

        // Act
        var recent = await ReadAsync(client, after);

        // Assert
        Assert.Empty(recent.Items);
        Assert.Equal(after, recent.Position);
        Assert.Empty(client.Reads);
    }

    static async Task<RecentStreams> ReadAsync(RealmClient client, ulong after)
    {
        IRecentStreamSource source = new FitzEventStore(client, new UnreadableSerializer());
        return await source.ReadRecentStreamsAsync("tenant", after, 5, TestContext.Current.CancellationToken);
    }

    sealed class UnreadableSerializer : IDomainEventSerializer
    {
        public ReadOnlyMemory<byte> Serialize(DomainEvent ev) => throw new NotSupportedException();

        public DomainEvent Deserialize(ReadOnlyMemory<byte> data) =>
            throw new InvalidOperationException("Ordering work must not deserialize events.");
    }

    // Holds one event per stream, committed at the time that equals its realm offset.
    sealed class RealmClient(int events, int pageSize, bool supported = true) : IStreamClient
    {
        internal List<ulong> Reads { get; } = [];

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            Task.FromResult(new StreamMetadata(0, 0, 0)
            {
                Scope = supported ? StreamMetadataScope.Realm : StreamMetadataScope.Unknown,
                NextOffset = supported ? (ulong)events : null,
                IsSupported = supported
            });

        public IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            CancellationToken ct = default
        )
        {
            Reads.Add(startOffset);
            var count = Math.Min(Math.Min((int)options!.BatchSize, pageSize), events - (int)startOffset);
            var items = Enumerable.Range((int)startOffset, count).Select(offset =>
            {
                var stream = $"stream://tenant/orders/{offset}";
                var record = new StreamRecord(stream, 0, (ulong)offset, (ulong)offset, null, new byte[] { 255 }, null, (ulong)offset);
                return new StreamReadItem(stream, StreamReadItemKind.Event, record);
            }).ToArray();
            var next = startOffset + (ulong)count;
            return new[] { new StreamReadBatch(items, startOffset, next, next == (ulong)events) }.ToAsyncEnumerable();
        }

        public Task<IStreamSession> BeginAsync(string route, ReadOnlyMemory<byte>? ingestMetadata = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
