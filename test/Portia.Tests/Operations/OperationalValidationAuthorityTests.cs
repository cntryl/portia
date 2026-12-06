namespace Cntryl.Portia;

/// <summary>Processing success consumes participant authority without turning advisory reads into guarantees.</summary>
public sealed partial class OperationalValidationAuthorityTests
{
    /// <summary>An advisory stock check passes, a competing reservation wins, and choreography records rejection idempotently.</summary>
    [Fact]
    public async Task ShouldRecordAuthoritativeRejectionAsSuccessfulProcessingGivenAdvisoryRace()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var repository = new AggregateRepository(events);
        var inventoryId = Uuid.CreateVersion4();
        var orderId = Uuid.CreateVersion4();
        var competingId = Uuid.CreateVersion4();
        var principal = new RequestDispatchContext(RequestActor.System);
        var inventory = new Inventory(inventoryId);
        inventory.AddStock();
        await repository.SaveAsync(inventory, principal, ct);
        var identity = new CheckpointIdentity("stock", EventStreamPattern.ForPattern("authority", "inventory"));
        await using var stockProjection = events.ReadAsync(identity.Pattern, EventCursor.Start, ct).GetAsyncEnumerator(ct);
        Assert.True(await stockProjection.MoveNextAsync());
        var stock = stockProjection.Current;
        var projectedCount = Assert.IsType<StockAdded>(stock.Event).Quantity;
        var observer = new ProjectionFreshnessObserver(events);
        var journal = new MemoryOperationalStore();
        var target = new OperationalTarget("reservations", "stream://authority/orders/*", OperationalScope.Global);
        var session = new OperationalSession(journal, new OperationalOptions(), new EmptyApplicationTopology(),
            TimeProvider.System);
        await session.AcquireAsync(target, "reactor", new OperationalProcessingSettings(512, 4096, 3, 1, 1),
            ProjectionCheckpoint.Start, ct);
        var reactor = new ReservationReactor(journal, repository);
        reactor.BindWorkload(new WorkloadIdentity(target.Processor), target.Processor);

        // Act
        var advisory = await observer.ObserveAsync(identity, projectedCount, new ProjectionCheckpoint(stock.NextCursor),
            DomainEventPosition.FromRecord(stock), ct);
        var order = new Order(orderId);
        order.Place(inventoryId);
        await repository.SaveAsync(order, principal, ct);
        var pending = (await repository.HydrateAsync(new Order(orderId), ct)).State;
        var competing = await repository.HydrateAsync(new Inventory(inventoryId), ct);
        var competingAccepted = competing.Reserve(competingId);
        await repository.SaveAsync(competing, principal, ct);
        var checkpoint = await new ReactorRunner(events).RunAsync(session, reactor, ProjectionCheckpoint.Start, ct: ct);
        var resolved = (await repository.HydrateAsync(new Order(orderId), ct)).State;
        _ = await new ReactorRunner(events).RunAsync(
            new ReservationReactor(new InMemoryProjectionCheckpointStore(), repository), ProjectionCheckpoint.Start, ct: ct);

        // Assert
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, advisory.Freshness.Status);
        Assert.Equal(1, advisory.Model);
        Assert.Equal("pending", pending);
        Assert.True(competingAccepted);
        Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
        Assert.Null(session.State.Block);
        Assert.All(session.State.Attempts, a => Assert.Equal("committed", a.Outcome));
        Assert.Equal("rejected", resolved);
        var decisions = new List<DomainEvent>();

        await foreach (var record in events.ReadAsync(inventory.Stream, 0, ct))
            decisions.Add(record.Event);

        var outcomes = new List<DomainEvent>();

        await foreach (var record in events.ReadAsync(order.Stream, 0, ct))
            outcomes.Add(record.Event);

        Assert.Equal(competingId, Assert.Single(decisions.OfType<ReservationAccepted>()).Reservation);
        Assert.Equal(Assert.Single(outcomes.OfType<OrderPlaced>()).Metadata.EventId,
            Assert.Single(decisions.OfType<ReservationRefused>()).Reservation);
        Assert.Single(outcomes.OfType<OrderRejected>());
        Assert.DoesNotContain(outcomes, outcome => outcome is OrderConfirmed);
    }

    /// <summary>Replay completes the parent transition without recording the participant's refusal twice.</summary>
    [Fact]
    public async Task ShouldLeaveOrderPendingGivenFailureAfterParticipantRefusal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var repository = new AggregateRepository(events);
        var inventory = new Inventory(Uuid.CreateVersion4());
        var order = new Order(Uuid.CreateVersion4());
        order.Place(inventory.Id);
        await repository.SaveAsync(order, new RequestDispatchContext(RequestActor.System), ct);
        var checkpoints = new InMemoryProjectionCheckpointStore();
        var reactor = new ReservationReactor(checkpoints, repository, new UnavailableOrderWriter(repository));
        var identity = new CheckpointIdentity(reactor.Name, reactor.Pattern);
        var runner = new ReactorRunner(events);

        // Act
        var failure = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: ct).AsTask());
        var checkpoint = await checkpoints.LoadAsync(identity, ct);
        var pending = await repository.HydrateAsync(new Order(order.Id), ct);
        var committedRefusal = await events.ReadRecordAsync(inventory.Stream, 0, ct);
        var resumed = await runner.RunAsync(new ReservationReactor(checkpoints, repository), checkpoint, ct: ct);

        // Assert
        Assert.IsType<IOException>(Assert.IsType<ProcessorFailureException>(failure).InnerException);
        Assert.Equal(ProjectionCheckpoint.Start, checkpoint);
        Assert.Equal("pending", pending.State);
        var refusal = Assert.IsType<ReservationRefused>(committedRefusal?.Event);
        Assert.NotEqual(ProjectionCheckpoint.Start, resumed);
        var resolved = await repository.HydrateAsync(new Order(order.Id), ct);
        Assert.Equal("rejected", resolved.State);
        var placed = await events.ReadRecordAsync(order.Stream, 0, ct);
        Assert.Equal(Assert.IsType<OrderPlaced>(placed?.Event).Metadata.EventId, refusal.Reservation);
        Assert.Null(await events.ReadRecordAsync(inventory.Stream, 1, ct));
        var rejected = await events.ReadRecordAsync(order.Stream, 1, ct);
        _ = Assert.IsType<OrderRejected>(rejected?.Event);
        Assert.Null(await events.ReadRecordAsync(order.Stream, 2, ct));
    }

    sealed class UnavailableOrderWriter(IAggregateWriter repository) : IAggregateWriter
    {
        public ValueTask SaveAsync<TAggregate>(TAggregate aggregate, IExecutionContext context, CancellationToken ct)
            where TAggregate : Aggregate => aggregate is Order
            ? ValueTask.FromException(new IOException("The order write is unavailable."))
            : repository.SaveAsync(aggregate, context, ct);
    }

    [Discriminator("test.authority.stockadded")]
    internal sealed record StockAdded(int Quantity) : DomainEvent;

    [Discriminator("test.authority.reservationaccepted")]
    internal sealed record ReservationAccepted(Uuid Reservation) : DomainEvent;

    [Discriminator("test.authority.reservationrefused")]
    internal sealed record ReservationRefused(Uuid Reservation) : DomainEvent;

    [Discriminator("test.authority.orderplaced")]
    internal sealed record OrderPlaced(Uuid Inventory) : DomainEvent;

    [Discriminator("test.authority.orderrejected")]
    internal sealed record OrderRejected : DomainEvent;

    [Discriminator("test.authority.orderconfirmed")]
    internal sealed record OrderConfirmed : DomainEvent;

    sealed class Inventory : Aggregate
    {
        readonly Dictionary<Uuid, bool> _decisions = [];

        internal Inventory(Uuid id) : base(id, new EventStreamAddress("authority", "inventory", id.ToString()))
        {
            On<StockAdded>(stock => Available += stock.Quantity);
            On<ReservationAccepted>(e =>
            {
                Available--;
                _decisions.Add(e.Reservation, true);
            });
            On<ReservationRefused>(e => _decisions.Add(e.Reservation, false));
        }

        internal int Available { get; private set; }
        internal void AddStock() => RaiseEvent(new StockAdded(1));

        internal bool Reserve(Uuid reservation)
        {
            if (_decisions.TryGetValue(reservation, out var existing))
                return existing;

            if (Available == 0)
            {
                RaiseEvent(new ReservationRefused(reservation));
                return false;
            }

            RaiseEvent(new ReservationAccepted(reservation));
            return true;
        }
    }

    sealed class Order : Aggregate
    {
        internal Order(Uuid id) : base(id, new EventStreamAddress("authority", "orders", id.ToString()))
        {
            On<OrderPlaced>(_ => State = "pending");
            On<OrderRejected>(_ => State = "rejected");
            On<OrderConfirmed>(_ => State = "confirmed");
        }

        internal string State { get; private set; } = "new";
        internal void Place(Uuid inventory) => RaiseEvent(new OrderPlaced(inventory));

        internal void Complete(bool accepted)
        {
            if (State != "pending")
                return;

            if (accepted)
                RaiseEvent(new OrderConfirmed());
            else
                RaiseEvent(new OrderRejected());
        }
    }

    internal sealed partial class ReservationReactor(
        IProjectionCheckpointStore checkpoints,
        IAggregateReader reader,
        IAggregateWriter writer) : Reactor(checkpoints, EventStreamPattern.ForPattern("authority", "orders")),
        IReactorHandler<OrderPlaced>
    {
        internal ReservationReactor(IProjectionCheckpointStore checkpoints, AggregateRepository repository)
            : this(checkpoints, repository, repository)
        {
        }

        public async ValueTask<Result> HandleAsync(IReactorContext<OrderPlaced> context, CancellationToken ct)
        {
            var inventory = await reader.HydrateAsync(new Inventory(context.Trigger.Inventory), ct);
            // This is the participant's atomic business decision, committed before completing Order.
            var accepted = inventory.Reserve(context.Trigger.Metadata.EventId);
            await writer.SaveAsync(inventory, context, ct);
            var order = await reader.HydrateAsync(new Order(context.Trigger.Metadata.AggregateId), ct);
            order.Complete(accepted);
            await writer.SaveAsync(order, context, ct);
            return Result.Success;
        }
    }
}
