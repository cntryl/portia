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
        var snapshot = new ProjectionSnapshot<int>(projectedCount, identity, new ProjectionCheckpoint(stock.NextCursor),
            DomainEventPosition.FromRecord(stock));
        var observer = new ProjectionFreshnessObserver(events);
        var journal = new MemoryOperationalStore();
        var target = new OperationalTarget("reservations", "stream://authority/orders/*", OperationalScope.Global);
        var session = new OperationalSession(journal, new OperationalOptions(), new EmptyApplicationTopology(),
            TimeProvider.System);
        await session.AcquireAsync(target, "reactor", new OperationalProcessingSettings(512, 4096, 3, 1, 1),
            ProjectionCheckpoint.Start, ct);
        var writer = new RecordingDecisionWriter(repository);
        using var services = CreateApplication(events, journal, writer);
        using var scope = services.CreateScope();
        var reactor = ResolveReactor(scope.ServiceProvider);
        reactor.BindWorkload(new WorkloadIdentity(target.Processor), target.Processor);
        using var replayServices = CreateApplication(events, new InMemoryProjectionCheckpointStore());
        using var replayScope = replayServices.CreateScope();
        var replay = ResolveReactor(replayScope.ServiceProvider);
        replay.BindWorkload(new WorkloadIdentity(target.Processor), target.Processor);

        // Act
        var advisory = (await observer.ObserveAsync<int>(snapshot, ct)).Value;
        var order = new Order(orderId);
        order.Place(inventoryId);
        await repository.SaveAsync(order, principal, ct);
        var pending = (await repository.HydrateAsync(new Order(orderId), ct)).State;
        var competing = await repository.HydrateAsync(new Inventory(inventoryId), ct);
        var competingAccepted = competing.Reserve(competingId);
        await repository.SaveAsync(competing, principal, ct);
        var checkpoint = await new ReactorRunner(events).RunAsync(session, reactor, ProjectionCheckpoint.Start, ct: ct);
        var resolved = (await repository.HydrateAsync(new Order(orderId), ct)).State;
        _ = await new ReactorRunner(events).RunAsync(replay, ProjectionCheckpoint.Start, ct: ct);

        // Assert
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, advisory.Freshness.Status);
        Assert.Equal(1, advisory.Model);
        Assert.Equal("pending", pending);
        Assert.True(competingAccepted);
        Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
        Assert.Null(session.State.Block);
        Assert.All(session.State.Attempts, a => Assert.Equal("committed", a.Outcome));
        Assert.Equal("rejected", resolved);
        Assert.Collection(writer.Decisions,
            attempt => Assert.IsAssignableFrom<IRequestContext<ReserveInventory>>(attempt),
            attempt => Assert.IsAssignableFrom<IRequestContext<CompleteOrderReservation>>(attempt));
        var decisions = new List<DomainEvent>();

        await foreach (var record in events.ReadAsync(inventory.Stream, 0, ct))
            decisions.Add(record.Event);

        var outcomes = new List<DomainEvent>();

        await foreach (var record in events.ReadAsync(order.Stream, 0, ct))
            outcomes.Add(record.Event);

        Assert.Equal(competingId, Assert.Single(decisions.OfType<ReservationAccepted>()).Reservation);
        var triggerId = Assert.Single(outcomes.OfType<OrderPlaced>()).Metadata.EventId;
        Assert.Equal(triggerId, Assert.Single(decisions.OfType<ReservationRefused>()).Reservation);
        Assert.All(writer.Decisions, context =>
        {
            var request = Assert.IsAssignableFrom<IRequestContext>(context);
            Assert.Equal(triggerId, request.CausationId);
            Assert.True(RequestActor.IsSystem(request.Actor));
        });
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
        var checkpoints = new InMemoryProjectionCheckpointStore();
        var runner = new ReactorRunner(events);
        using var recoveredServices = CreateApplication(events, checkpoints);
        using var recoveredScope = recoveredServices.CreateScope();
        var recovered = ResolveReactor(recoveredScope.ServiceProvider);
        var inventory = new Inventory(Uuid.CreateVersion4());
        var previous = new Order(Uuid.CreateVersion4());
        previous.Place(inventory.Id);
        await repository.SaveAsync(previous, new RequestDispatchContext(RequestActor.System), ct);
        var placedCheckpoint = await runner.RunAsync(recovered, ProjectionCheckpoint.Start, ct: ct);
        var previousCheckpoint = await runner.RunAsync(recovered, placedCheckpoint, ct: ct);
        var pendingInventory = new Inventory(Uuid.CreateVersion4());
        var order = new Order(Uuid.CreateVersion4());
        order.Place(pendingInventory.Id);
        await repository.SaveAsync(order, new RequestDispatchContext(RequestActor.System), ct);
        using var failingServices = CreateApplication(events, checkpoints, new UnavailableOrderWriter(repository));
        using var failingScope = failingServices.CreateScope();
        var reactor = ResolveReactor(failingScope.ServiceProvider);
        var identity = new CheckpointIdentity(reactor.Name, reactor.Pattern);

        // Act
        var failure = await Record.ExceptionAsync(() => runner.RunAsync(reactor, previousCheckpoint, ct: ct).AsTask());
        var checkpoint = await checkpoints.LoadAsync(identity, ct);
        var pending = await repository.HydrateAsync(new Order(order.Id), ct);
        var committedRefusal = await events.ReadRecordAsync(pendingInventory.Stream, 0, ct);
        var resumed = await runner.RunAsync(recovered, checkpoint, ct: ct);

        // Assert
        Assert.IsType<IOException>(Assert.IsType<ProcessorFailureException>(failure).InnerException);
        Assert.NotEqual(ProjectionCheckpoint.Start, previousCheckpoint);
        Assert.Equal(previousCheckpoint, checkpoint);
        Assert.Equal("pending", pending.State);
        var refusal = Assert.IsType<ReservationRefused>(committedRefusal?.Event);
        Assert.NotEqual(previousCheckpoint, resumed);
        var resolved = await repository.HydrateAsync(new Order(order.Id), ct);
        Assert.Equal("rejected", resolved.State);
        var placed = await events.ReadRecordAsync(order.Stream, 0, ct);
        Assert.Equal(Assert.IsType<OrderPlaced>(placed?.Event).Metadata.EventId, refusal.Reservation);
        Assert.Null(await events.ReadRecordAsync(pendingInventory.Stream, 1, ct));
        var rejected = await events.ReadRecordAsync(order.Stream, 1, ct);
        _ = Assert.IsType<OrderRejected>(rejected?.Event);
        Assert.Null(await events.ReadRecordAsync(order.Stream, 2, ct));
    }

    /// <summary>A lost receiver reply leaves progress pending until replay recovers its committed refusal.</summary>
    [Fact]
    public async Task ShouldResolveCommittedRefusalOnReplayGivenReceiverLostItsReply()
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
        using var unreliable = CreateApplication(events, checkpoints, new LostReservationReplyWriter(repository));
        using var unreliableScope = unreliable.CreateScope();
        var reactor = ResolveReactor(unreliableScope.ServiceProvider);
        var runner = new ReactorRunner(events);
        var identity = new CheckpointIdentity(reactor.Name, reactor.Pattern);
        using var stillUnavailable = CreateApplication(events, checkpoints, new UnavailableOrderWriter(repository));
        using var replayScope = stillUnavailable.CreateScope();
        var stillPending = ResolveReactor(replayScope.ServiceProvider);
        using var live = CreateApplication(events, checkpoints);
        using var liveScope = live.CreateScope();
        var recovered = ResolveReactor(liveScope.ServiceProvider);

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: ct).AsTask());
        var savedCheckpoint = await checkpoints.LoadAsync(identity, ct);
        var pending = await repository.HydrateAsync(new Order(order.Id), ct);
        var committed = await events.ReadRecordAsync(inventory.Stream, 0, ct);
        var replenished = await repository.HydrateAsync(new Inventory(inventory.Id), ct);
        replenished.AddStock();
        await repository.SaveAsync(replenished, new RequestDispatchContext(RequestActor.System), ct);
        var replayError = await Record.ExceptionAsync(() => runner.RunAsync(stillPending, savedCheckpoint, ct: ct).AsTask());
        var replayCheckpoint = await checkpoints.LoadAsync(identity, ct);
        var pendingAfterReplay = await repository.HydrateAsync(new Order(order.Id), ct);
        var resolvedCheckpoint = await runner.RunAsync(recovered, replayCheckpoint, ct: ct);

        // Assert
        Assert.IsType<IOException>(Assert.IsType<ProcessorFailureException>(error).InnerException);
        Assert.Equal(ProjectionCheckpoint.Start, savedCheckpoint);
        Assert.Equal("pending", pending.State);
        Assert.IsType<IOException>(Assert.IsType<ProcessorFailureException>(replayError).InnerException);
        Assert.Equal(savedCheckpoint, replayCheckpoint);
        Assert.Equal("pending", pendingAfterReplay.State);
        var placed = Assert.IsType<OrderPlaced>((await events.ReadRecordAsync(order.Stream, 0, ct))?.Event);
        Assert.Equal(placed.Metadata.EventId, Assert.IsType<ReservationRefused>(committed?.Event).Reservation);
        Assert.IsType<StockAdded>((await events.ReadRecordAsync(inventory.Stream, 1, ct))?.Event);
        Assert.Null(await events.ReadRecordAsync(inventory.Stream, 2, ct));
        Assert.IsType<OrderRejected>((await events.ReadRecordAsync(order.Stream, 1, ct))?.Event);
        Assert.Null(await events.ReadRecordAsync(order.Stream, 2, ct));
        Assert.NotEqual(ProjectionCheckpoint.Start, resolvedCheckpoint);
    }

    /// <summary>A rejected authorization leaves the participant and parent decisions unresolved.</summary>
    [Fact]
    public async Task ShouldPreservePendingOrderGivenParticipantAuthorizationFailure()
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
        using var services = CreateApplication(events, checkpoints, forbidReservation: true);
        using var scope = services.CreateScope();
        var reactor = ResolveReactor(scope.ServiceProvider);

        // Act
        var failure = await Record.ExceptionAsync(() =>
            new ReactorRunner(events).RunAsync(reactor, ProjectionCheckpoint.Start, ct: ct).AsTask());

        // Assert
        var incomplete = Assert.IsType<ProcessorFailureException>(failure);
        Assert.Equal(RequestErrorKind.Forbidden, Assert.IsType<RequestError>(incomplete.Error).Kind);
        Assert.Equal(ProjectionCheckpoint.Start,
            await checkpoints.LoadAsync(new CheckpointIdentity(reactor.Name, reactor.Pattern), ct));
        Assert.Equal("pending", (await repository.HydrateAsync(new Order(order.Id), ct)).State);
        Assert.Null(await events.ReadRecordAsync(inventory.Stream, 0, ct));
        Assert.Null(await events.ReadRecordAsync(order.Stream, 1, ct));
    }

    static Reactor ResolveReactor(IServiceProvider services) =>
        services.GetRequiredService<ReactorRegistration>().Resolve(services);

    static ServiceProvider CreateApplication(
        IEventStore events,
        IProjectionCheckpointStore checkpoints,
        IAggregateWriter? writer = null,
        bool forbidReservation = false
    )
    {
        var services = new ServiceCollection();
        _ = services.AddSingleton(events);
        _ = services.AddSingleton(checkpoints);

        if (writer is not null)
            _ = services.AddSingleton(writer);

        var application = services.AddPortia().RequireRequestActors().AddRequestHandler<ReserveInventoryHandler>()
            .AddRequestHandler<CompleteOrderReservationHandler>()
            .AddReactor<ReservationReactor>("reservations", EventStreamPattern.ForPattern("authority", "orders"));

        if (forbidReservation)
            _ = application.AddRequestAuthorizer<ReservationAuthorizer>();

        return services.BuildServiceProvider();
    }

    sealed class UnavailableOrderWriter(IAggregateWriter repository) : IAggregateWriter
    {
        public ValueTask SaveAsync<TAggregate>(TAggregate aggregate, IExecutionContext context, CancellationToken ct)
            where TAggregate : Aggregate => aggregate is Order
            ? ValueTask.FromException(new IOException("The order write is unavailable."))
            : repository.SaveAsync(aggregate, context, ct);
    }

    sealed class LostReservationReplyWriter(IAggregateWriter repository) : IAggregateWriter
    {
        public async ValueTask SaveAsync<TAggregate>(TAggregate aggregate, IExecutionContext context, CancellationToken ct)
            where TAggregate : Aggregate
        {
            await repository.SaveAsync(aggregate, context, ct);

            if (aggregate is Inventory)
                throw new IOException("The receiver committed before its reply was lost.");
        }
    }

    sealed class RecordingDecisionWriter(IAggregateWriter repository) : IAggregateWriter
    {
        public List<IExecutionContext> Decisions { get; } = [];

        public ValueTask SaveAsync<TAggregate>(TAggregate aggregate, IExecutionContext context, CancellationToken ct)
            where TAggregate : Aggregate
        {
            Decisions.Add(context);
            return repository.SaveAsync(aggregate, context, ct);
        }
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

    internal enum ReservationDecision
    {
        Accepted,
        Refused
    }

    internal sealed record ReserveInventory(Uuid InventoryId, Uuid RequestId)
        : IRequest<ReservationDecision>, IIdentifiedRequest, ISystemRequest;

    internal sealed record CompleteOrderReservation(Uuid OrderId, ReservationDecision Decision, Uuid RequestId)
        : IRequest, IIdentifiedRequest, ISystemRequest;

    internal sealed class ReservationAuthorizer : IRequestAuthorizer<ReserveInventory>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<ReserveInventory> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Failure(RequestError.Forbidden("Reservation access was denied.")));
    }

    internal sealed class ReserveInventoryHandler(IAggregateReader reader, IAggregateWriter writer)
        : IRequestHandler<ReserveInventory, ReservationDecision>
    {
        public async ValueTask<Result<ReservationDecision>> HandleAsync(
            IRequestContext<ReserveInventory> context,
            CancellationToken ct
        )
        {
            var inventory = await reader.HydrateAsync(new Inventory(context.Request.InventoryId), ct);
            var accepted = inventory.Reserve(context.Request.RequestId);
            await writer.SaveAsync(inventory, context, ct);
            return Result<ReservationDecision>.Success(accepted ? ReservationDecision.Accepted : ReservationDecision.Refused);
        }
    }

    internal sealed class CompleteOrderReservationHandler(IAggregateReader reader, IAggregateWriter writer)
        : IRequestHandler<CompleteOrderReservation>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<CompleteOrderReservation> context, CancellationToken ct)
        {
            var order = await reader.HydrateAsync(new Order(context.Request.OrderId), ct);
            order.Complete(context.Request.Decision == ReservationDecision.Accepted);
            await writer.SaveAsync(order, context, ct);
            return Result.Success;
        }
    }

    internal sealed class ReservationReactor(IRequestBus requests) : IReactorHandler<OrderPlaced>
    {
        public async ValueTask<Result> HandleAsync(IReactorContext<OrderPlaced> context, CancellationToken ct)
        {
            var outcome = await requests.SendAsync(new ReserveInventory(context.Trigger.Inventory,
                context.Trigger.Metadata.EventId), context, ct);

            if (!outcome.IsSuccess)
                return Result.Failure(outcome.Error);

            return await requests.SendAsync(new CompleteOrderReservation(context.Trigger.Metadata.AggregateId,
                outcome.Value, context.CreateEffectId("complete-order-reservation")), context, ct);
        }
    }
}
