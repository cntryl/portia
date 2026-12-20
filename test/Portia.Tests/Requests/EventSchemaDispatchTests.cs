namespace Cntryl.Portia;

/// <summary>Exercises a rolling deploy through normal dispatch and aggregate hydration.</summary>
public sealed class EventSchemaDispatchTests
{
    /// <summary>An older host can replay old writes and defers a replay once a writer emits the new schema.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReplayOrDeferGivenStoredOrderSchema(bool writeNewVersion)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var orderId = Uuid.CreateVersion4();
        var oldReader = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV1>(1, "OrderPlaced"));
        var upgradedReader = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<OrderPlacedV1>(1, "OrderPlaced").Register<OrderPlacedV2>(2, "OrderPlaced"));
        var stream = Order.StreamFor(orderId);
        var stored = writeNewVersion
            ? upgradedReader.Serialize(DomainEventSeed.Attach(new OrderPlacedV2(100, "USD"), orderId, 1))
            : upgradedReader.Serialize(DomainEventSeed.Attach(new OrderPlacedV1(100), orderId, 1));
        var oldStore = new PlacementReplayStore(stream, stored, oldReader);
        var upgradedStore = new PlacementReplayStore(stream, stored, upgradedReader);
        using var oldHost = CreateHost(oldStore);
        using var upgradedHost = CreateHost(upgradedStore);
        var request = new PlaceRecordedOrder(orderId, 100);

        // Act
        var oldResult = await oldHost.Bus.SendAsync(request, RequestActor.System, ct: ct);
        var replayed = await upgradedHost.Bus.SendAsync(request, RequestActor.System, ct: ct);

        // Assert
        if (writeNewVersion)
        {
            Assert.Equal(RequestErrorKind.Unavailable, oldResult.Error?.Kind);
            Assert.True(oldResult.Error?.IsTransient);
        }
        else
        {
            Assert.True(oldResult.IsSuccess);
        }

        Assert.True(replayed.IsSuccess);
        Assert.Equal(0, oldStore.Appends);
        Assert.Equal(0, upgradedStore.Appends);
        var fact = Assert.Single(await upgradedStore.ReadAsync(stream, 0, ct).ToListAsync(ct));
        Assert.Equal(stream, fact.Stream);
        Assert.Equal(0UL, fact.ResourceOffset);
        Assert.Equal(orderId, fact.Event.Metadata.AggregateId);
        Assert.Equal(100, writeNewVersion
            ? Assert.IsType<OrderPlacedV2>(fact.Event).AmountCents
            : Assert.IsType<OrderPlacedV1>(fact.Event).AmountCents);
    }

    static TestRequestBus CreateHost(PlacementReplayStore store) => TestRequestBus.Create(
        register: portia => portia.AddRequestHandler<PlaceRecordedOrderHandler>(),
        configure: services => services.AddSingleton<IEventStore>(store));

    internal sealed record PlaceRecordedOrder(Uuid OrderId, int AmountCents) : IRequest;

    internal sealed class PlaceRecordedOrderHandler(IAggregateExecutor executor) : IRequestHandler<PlaceRecordedOrder>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<PlaceRecordedOrder> context, CancellationToken ct) =>
            executor.ExecuteAsync(new Order(context.Request.OrderId),
                order => AggregateOutcome.CommitOnSuccess(order.Place(context.Request.AmountCents)), context, ct);
    }

    sealed class Order : Aggregate
    {
        int? _amount;

        internal Order(Uuid id) : base(id, StreamFor(id))
        {
            On<OrderPlacedV1>(ev => _amount = ev.AmountCents);
            On<OrderPlacedV2>(ev => _amount = ev.AmountCents);
        }

        internal static EventStreamAddress StreamFor(Uuid id) => new("test", "orders", id.ToString());

        internal Result Place(int amount)
        {
            if (_amount is { } committed)
                return committed == amount ? Result.Success : RequestError.Conflict("The order already has a different amount.");

            RaiseEvent(new OrderPlacedV2(amount, "USD"));
            return Result.Success;
        }
    }

    sealed class PlacementReplayStore(EventStreamAddress address, ReadOnlyMemory<byte> stored, IDomainEventSerializer serializer) : IEventStore
    {
        internal int Appends { get; private set; }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            stream == address && fromOffset == 0
                ? new[] { stored }.Select(bytes => new DomainEventRecord(address, serializer.Deserialize(bytes), 0, EventCursor.Start))
                    .ToAsyncEnumerable()
                : AsyncEnumerable.Empty<DomainEventRecord>();

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask AppendAsync(
            EventStreamAddress stream,
            ulong expectedStreamPosition,
            IReadOnlyList<DomainEvent> events,
            CancellationToken ct = default
        )
        {
            Appends++;
            throw new InvalidOperationException("A replay of an already placed order cannot append another decision.");
        }
    }
}
