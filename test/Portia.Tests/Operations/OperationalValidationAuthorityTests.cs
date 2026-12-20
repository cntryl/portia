namespace Cntryl.Portia;

/// <summary>Processing success consumes participant authority without turning advisory reads into guarantees.</summary>
public sealed partial class OperationalValidationAuthorityTests
{
    /// <summary>Asking for a sold unit under new reservation IDs leaves its stream bounded.</summary>
    [Fact]
    public async Task ShouldKeepInventoryHistoryBoundedGivenDifferentReservationAttempts()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var repository = new AggregateRepository(events);
        var inventory = new StockUnit(Uuid.CreateVersion4());
        inventory.Offer();
        var winner = Uuid.CreateVersion4();
        Assert.True(inventory.Reserve(winner).Value.Accepted);
        await repository.SaveAsync(inventory, new RequestDispatchContext(RequestActor.System), ct);
        using var services = CreateApplication(events, new InMemoryProjectionCheckpointStore());
        using var scope = services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var first = new ReserveInventory(inventory.Id, Uuid.CreateVersion4());
        var second = new ReserveInventory(inventory.Id, Uuid.CreateVersion4());

        // Act
        var firstOutcome = await bus.SendAsync(first, RequestActor.System, ct);
        var secondOutcome = await bus.SendAsync(second, RequestActor.System, ct);

        // Assert
        Assert.True(firstOutcome.IsSuccess);
        Assert.Equal(new ReservationOutcome(inventory.Id, first.RequestId, winner), firstOutcome.Value);
        Assert.False(firstOutcome.Value.Accepted);
        Assert.True(secondOutcome.IsSuccess);
        Assert.Equal(new ReservationOutcome(inventory.Id, second.RequestId, winner), secondOutcome.Value);
        Assert.False(secondOutcome.Value.Accepted);
        Assert.Equal(winner, Assert.IsType<ReservationAccepted>((await events.ReadRecordAsync(inventory.Stream, 1, ct))?.Event).Reservation);
        Assert.Null(await events.ReadRecordAsync(inventory.Stream, 2, ct));
    }

    /// <summary>Repeating placement after confirmation preserves the order's terminal outcome.</summary>
    [Theory]
    [InlineData(false, RequestErrorKind.Conflict)]
    [InlineData(true, null)]
    public void ShouldPreserveConfirmationGivenPlacementReplay(bool sameInventory, RequestErrorKind? error)
    {
        // Arrange
        var inventoryId = Uuid.CreateVersion4();
        var placed = new OrderPlaced(inventoryId);
        var scenario = new AggregateScenario<Order>(new Order(Uuid.CreateVersion4())).Given(placed);
        var reservation = placed.Metadata.EventId;
        _ = scenario.Given(new OrderConfirmed(new ReservationOutcome(inventoryId, reservation, reservation)));
        var requestedInventory = sameInventory ? inventoryId : Uuid.CreateVersion4();

        // Act
        var result = scenario.WhenCommitOnSuccess(order => order.Place(requestedInventory));

        // Assert
        Assert.Equal(sameInventory, result.IsSuccess);
        Assert.Equal(error, result.Error?.Kind);
        Assert.Equal(OrderState.Confirmed, scenario.Aggregate.State);
        Assert.Empty(scenario.PendingEvents);
    }

    /// <summary>An order accepts only the outcome of its own pending inventory reservation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldKeepOrderPendingGivenUnrelatedReservationOutcome(bool differentInventory)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var repository = new AggregateRepository(events);
        var inventoryId = Uuid.CreateVersion4();
        var order = new Order(Uuid.CreateVersion4());
        Assert.True(order.Place(inventoryId).IsSuccess);
        await repository.SaveAsync(order, new RequestDispatchContext(RequestActor.System), ct);
        var placed = Assert.IsType<OrderPlaced>((await events.ReadRecordAsync(order.Stream, 0, ct))?.Event);
        var reservation = differentInventory ? placed.Metadata.EventId : Uuid.CreateVersion4();
        var outcome = new ReservationOutcome(differentInventory ? Uuid.CreateVersion4() : inventoryId, reservation, reservation);
        using var services = CreateApplication(events, new InMemoryProjectionCheckpointStore());
        using var scope = services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        // Act
        var result = await bus.SendAsync(new CompleteOrderReservation(order.Id, outcome, Uuid.CreateVersion4()),
            RequestActor.System, ct);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Conflict, result.Error.Kind);
        Assert.Equal(OrderState.PendingReservation, (await repository.HydrateAsync(new Order(order.Id), ct)).State);
        Assert.Null(await events.ReadRecordAsync(order.Stream, 1, ct));
    }

    /// <summary>Repeating a committed outcome is harmless and a contradictory outcome is rejected.</summary>
    [Theory]
    [InlineData(false, RequestErrorKind.Conflict)]
    [InlineData(true, null)]
    public async Task ShouldPreserveConfirmationGivenReservationOutcomeReplay(bool accepted, RequestErrorKind? error)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var repository = new AggregateRepository(events);
        var inventory = new StockUnit(Uuid.CreateVersion4());
        var order = new Order(Uuid.CreateVersion4());
        var actor = new RequestDispatchContext(RequestActor.System);
        inventory.Offer();
        await repository.SaveAsync(inventory, actor, ct);
        Assert.True(order.Place(inventory.Id).IsSuccess);
        await repository.SaveAsync(order, actor, ct);
        using var services = CreateApplication(events, new InMemoryProjectionCheckpointStore());
        using var scope = services.CreateScope();
        var reactor = ResolveReactor(scope.ServiceProvider);
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var checkpoint = await new ReactorRunner(events).RunAsync(reactor, ProjectionCheckpoint.Start, ct: ct);
        var placed = Assert.IsType<OrderPlaced>((await events.ReadRecordAsync(order.Stream, 0, ct))?.Event);
        var confirmed = Assert.IsType<OrderConfirmed>((await events.ReadRecordAsync(order.Stream, 1, ct))?.Event);
        var requestId = Assert.IsType<Uuid>(confirmed.Metadata.CausationId);
        var reservation = Assert.IsType<ReservationAccepted>((await events.ReadRecordAsync(inventory.Stream, 1, ct))?.Event);
        var outcome = new ReservationOutcome(inventory.Id, reservation.Reservation,
            accepted ? reservation.Reservation : Uuid.CreateVersion4());

        // Act
        var result = await bus.SendAsync(new CompleteOrderReservation(order.Id, outcome, requestId),
            RequestActor.System, ct);

        // Assert
        Assert.Equal(accepted, result.IsSuccess);
        Assert.Equal(error, result.Error?.Kind);
        Assert.Equal(placed.Metadata.EventId, reservation.Reservation);
        Assert.Equal(new ReservationOutcome(inventory.Id, reservation.Reservation, reservation.Reservation), confirmed.Outcome);
        Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
        Assert.Equal(OrderState.Confirmed, (await repository.HydrateAsync(new Order(order.Id), ct)).State);
        Assert.Null(await events.ReadRecordAsync(order.Stream, 2, ct));
        Assert.Null(await events.ReadRecordAsync(inventory.Stream, 2, ct));
    }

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
        var inventory = new StockUnit(inventoryId);
        inventory.Offer();
        await repository.SaveAsync(inventory, principal, ct);
        var identity = new CheckpointIdentity("stock", EventStreamPattern.ForPattern("authority", "inventory"));
        await using var stockProjection = events.ReadAsync(identity.Pattern, EventCursor.Start, ct).GetAsyncEnumerator(ct);
        Assert.True(await stockProjection.MoveNextAsync());
        var stock = stockProjection.Current;
        _ = Assert.IsType<StockOffered>(stock.Event);
        var snapshot = new ProjectionSnapshot<int>(1, identity, new ProjectionCheckpoint(stock.NextCursor),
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
        var placement = order.Place(inventoryId);
        await repository.SaveAsync(order, principal, ct);
        var pending = (await repository.HydrateAsync(new Order(orderId), ct)).State;
        var competing = await repository.HydrateAsync(new StockUnit(inventoryId), ct);
        var competingOutcome = competing.Reserve(competingId);
        await repository.SaveAsync(competing, principal, ct);
        var checkpoint = await new ReactorRunner(events).RunAsync(session, reactor, ProjectionCheckpoint.Start, ct: ct);
        var resolved = (await repository.HydrateAsync(new Order(orderId), ct)).State;
        _ = await new ReactorRunner(events).RunAsync(replay, ProjectionCheckpoint.Start, ct: ct);

        // Assert
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, advisory.Freshness.Status);
        Assert.Equal(1, advisory.Model);
        Assert.True(placement.IsSuccess);
        Assert.Equal(OrderState.PendingReservation, pending);
        Assert.True(competingOutcome.IsSuccess);
        Assert.True(competingOutcome.Value.Accepted);
        Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
        Assert.Null(session.State.Block);
        Assert.All(session.State.Attempts, a => Assert.Equal("committed", a.Outcome));
        Assert.Equal(OrderState.Rejected, resolved);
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
        Assert.Equal(2, decisions.Count);
        Assert.All(writer.Decisions, context =>
        {
            var request = Assert.IsAssignableFrom<IRequestContext>(context);
            Assert.Equal(triggerId, request.CausationId);
            Assert.True(RequestActor.IsSystem(request.Actor));
        });
        var rejected = Assert.Single(outcomes.OfType<OrderRejected>());
        Assert.Equal(new ReservationOutcome(inventoryId, triggerId, competingId), rejected.Outcome);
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
        var inventory = new StockUnit(Uuid.CreateVersion4());
        inventory.Offer();
        var winner = Uuid.CreateVersion4();
        Assert.True(inventory.Reserve(winner).Value.Accepted);
        var actor = new RequestDispatchContext(RequestActor.System);
        await repository.SaveAsync(inventory, actor, ct);
        var previous = new Order(Uuid.CreateVersion4());
        Assert.True(previous.Place(inventory.Id).IsSuccess);
        await repository.SaveAsync(previous, actor, ct);
        var placedCheckpoint = await runner.RunAsync(recovered, ProjectionCheckpoint.Start, ct: ct);
        var previousCheckpoint = await runner.RunAsync(recovered, placedCheckpoint, ct: ct);
        var order = new Order(Uuid.CreateVersion4());
        Assert.True(order.Place(inventory.Id).IsSuccess);
        await repository.SaveAsync(order, actor, ct);
        using var failingServices = CreateApplication(events, checkpoints, new UnavailableOrderWriter(repository));
        using var failingScope = failingServices.CreateScope();
        var reactor = ResolveReactor(failingScope.ServiceProvider);
        var identity = new CheckpointIdentity(reactor.Name, reactor.Pattern);

        // Act
        var failure = await Record.ExceptionAsync(() => runner.RunAsync(reactor, previousCheckpoint, ct: ct).AsTask());
        var checkpoint = await checkpoints.LoadAsync(identity, ct);
        var pending = await repository.HydrateAsync(new Order(order.Id), ct);
        var committedWinner = await events.ReadRecordAsync(inventory.Stream, 1, ct);
        var resumed = await runner.RunAsync(recovered, checkpoint, ct: ct);

        // Assert
        Assert.IsType<IOException>(Assert.IsType<ProcessorFailureException>(failure).InnerException);
        Assert.NotEqual(ProjectionCheckpoint.Start, previousCheckpoint);
        Assert.Equal(previousCheckpoint, checkpoint);
        Assert.Equal(OrderState.PendingReservation, pending.State);
        Assert.Equal(winner, Assert.IsType<ReservationAccepted>(committedWinner?.Event).Reservation);
        Assert.NotEqual(previousCheckpoint, resumed);
        var resolved = await repository.HydrateAsync(new Order(order.Id), ct);
        Assert.Equal(OrderState.Rejected, resolved.State);
        var placed = await events.ReadRecordAsync(order.Stream, 0, ct);
        var reservation = Assert.IsType<OrderPlaced>(placed?.Event).Metadata.EventId;
        Assert.Null(await events.ReadRecordAsync(inventory.Stream, 2, ct));
        var rejected = await events.ReadRecordAsync(order.Stream, 1, ct);
        Assert.Equal(new ReservationOutcome(inventory.Id, reservation, winner), Assert.IsType<OrderRejected>(rejected?.Event).Outcome);
        Assert.Null(await events.ReadRecordAsync(order.Stream, 2, ct));
    }

    /// <summary>A lost receiver reply leaves progress pending until replay recovers the decision.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldResolveCommittedReservationOnReplayGivenReceiverLostItsReply(bool available)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var events = new InMemoryEventStore();
        var repository = new AggregateRepository(events);
        var inventory = new StockUnit(Uuid.CreateVersion4());
        inventory.Offer();
        var actor = new RequestDispatchContext(RequestActor.System);
        var competingId = Uuid.CreateVersion4();

        if (!available)
            Assert.True(inventory.Reserve(competingId).Value.Accepted);

        await repository.SaveAsync(inventory, actor, ct);
        var order = new Order(Uuid.CreateVersion4());
        Assert.True(order.Place(inventory.Id).IsSuccess);
        await repository.SaveAsync(order, actor, ct);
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
        var committed = await events.ReadRecordAsync(inventory.Stream, 1, ct);
        var replenished = new StockUnit(Uuid.CreateVersion4());
        replenished.Offer();
        await repository.SaveAsync(replenished, actor, ct);
        var replayError = await Record.ExceptionAsync(() => runner.RunAsync(stillPending, savedCheckpoint, ct: ct).AsTask());
        var replayCheckpoint = await checkpoints.LoadAsync(identity, ct);
        var pendingAfterReplay = await repository.HydrateAsync(new Order(order.Id), ct);
        var resolvedCheckpoint = await runner.RunAsync(recovered, replayCheckpoint, ct: ct);

        // Assert
        Assert.IsType<IOException>(Assert.IsType<ProcessorFailureException>(error).InnerException);
        Assert.Equal(ProjectionCheckpoint.Start, savedCheckpoint);
        Assert.Equal(OrderState.PendingReservation, pending.State);
        Assert.IsType<IOException>(Assert.IsType<ProcessorFailureException>(replayError).InnerException);
        Assert.Equal(savedCheckpoint, replayCheckpoint);
        Assert.Equal(OrderState.PendingReservation, pendingAfterReplay.State);
        var placed = Assert.IsType<OrderPlaced>((await events.ReadRecordAsync(order.Stream, 0, ct))?.Event);
        var reservation = placed.Metadata.EventId;
        Assert.Equal(available ? reservation : competingId, Assert.IsType<ReservationAccepted>(committed?.Event).Reservation);
        Assert.Null(await events.ReadRecordAsync(inventory.Stream, 2, ct));
        var resolved = await repository.HydrateAsync(new Order(order.Id), ct);
        Assert.Equal(available ? OrderState.Confirmed : OrderState.Rejected, resolved.State);
        Assert.Null(await events.ReadRecordAsync(replenished.Stream, 1, ct));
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
        var inventory = new StockUnit(Uuid.CreateVersion4());
        var order = new Order(Uuid.CreateVersion4());
        Assert.True(order.Place(inventory.Id).IsSuccess);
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
        Assert.Equal(OrderState.PendingReservation, (await repository.HydrateAsync(new Order(order.Id), ct)).State);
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
            .AddRequestActorPolicy<ReserveInventory>(RequestActorPolicy.System)
            .AddRequestActorPolicy<CompleteOrderReservation>(RequestActorPolicy.System)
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

            if (aggregate is StockUnit)
                throw new IOException("The receiver lost its reply after resolving the reservation.");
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

    [Discriminator("test.authority.stockoffered")]
    internal sealed record StockOffered : DomainEvent;

    [Discriminator("test.authority.reservationaccepted")]
    internal sealed record ReservationAccepted(Uuid Reservation) : DomainEvent;

    [Discriminator("test.authority.orderplaced")]
    internal sealed record OrderPlaced(Uuid Inventory) : DomainEvent;

    [Discriminator("test.authority.orderrejected")]
    internal sealed record OrderRejected(ReservationOutcome Outcome) : DomainEvent;

    [Discriminator("test.authority.orderconfirmed")]
    internal sealed record OrderConfirmed(ReservationOutcome Outcome) : DomainEvent;

    sealed class StockUnit : Aggregate
    {
        bool _offered;
        Uuid? _reservedFor;

        internal StockUnit(Uuid id) : base(id, new EventStreamAddress("authority", "inventory", id.ToString()))
        {
            On<StockOffered>(_ => _offered = true);
            On<ReservationAccepted>(accepted => _reservedFor = accepted.Reservation);
        }

        internal void Offer()
        {
            if (!_offered)
                RaiseEvent(new StockOffered());
        }

        internal Result<ReservationOutcome> Reserve(Uuid reservation)
        {
            if (_reservedFor is { } winner)
                return new ReservationOutcome(Id, reservation, winner);

            if (!_offered)
                return RequestError.NotFound("The stock unit has not been offered.");

            RaiseEvent(new ReservationAccepted(reservation));
            return new ReservationOutcome(Id, reservation, reservation);
        }
    }

    enum OrderState
    {
        New,
        PendingReservation,
        Confirmed,
        Rejected
    }

    sealed class Order : Aggregate
    {
        OrderPlaced? _placement;
        ReservationOutcome? _outcome;

        internal Order(Uuid id) : base(id, new EventStreamAddress("authority", "orders", id.ToString()))
        {
            On<OrderPlaced>(placed =>
            {
                _placement = placed;
                State = OrderState.PendingReservation;
            });
            On<OrderRejected>(rejected =>
            {
                _outcome = rejected.Outcome;
                State = OrderState.Rejected;
            });
            On<OrderConfirmed>(confirmed =>
            {
                _outcome = confirmed.Outcome;
                State = OrderState.Confirmed;
            });
        }

        internal OrderState State { get; private set; } = OrderState.New;

        internal Result Place(Uuid inventory)
        {
            if (_placement is { } placed)
            {
                return placed.Inventory == inventory
                    ? Result.Success
                    : RequestError.Conflict("This order already requests a different stock unit.");
            }

            RaiseEvent(new OrderPlaced(inventory));
            return Result.Success;
        }

        internal Result CompleteReservation(ReservationOutcome outcome)
        {
            if (_placement is null || _placement.Inventory != outcome.InventoryId
                || _placement.Metadata.EventId != outcome.ReservationId)
            {
                return RequestError.Conflict("This outcome does not match the order's reservation.");
            }

            if (_outcome is { } recorded)
            {
                return recorded == outcome
                    ? Result.Success
                    : RequestError.Conflict("This order already recorded a different reservation outcome.");
            }

            if (outcome.Accepted)
                RaiseEvent(new OrderConfirmed(outcome));
            else
                RaiseEvent(new OrderRejected(outcome));

            return Result.Success;
        }
    }

    internal sealed record ReservationOutcome(Uuid InventoryId, Uuid ReservationId, Uuid ReservedFor)
    {
        internal bool Accepted => ReservationId == ReservedFor;
    }

    internal sealed record ReserveInventory(Uuid InventoryId, Uuid RequestId)
        : IRequest<ReservationOutcome>, IIdentifiedRequest;

    internal sealed record CompleteOrderReservation(Uuid OrderId, ReservationOutcome Outcome, Uuid RequestId)
        : IRequest, IIdentifiedRequest;

    internal sealed class ReservationAuthorizer : IRequestAuthorizer<ReserveInventory>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<ReserveInventory> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Failure(RequestError.Forbidden("Reservation access was denied.")));
    }

    internal sealed class ReserveInventoryHandler(IAggregateExecutor aggregates)
        : IRequestHandler<ReserveInventory, ReservationOutcome>
    {
        public ValueTask<Result<ReservationOutcome>> HandleAsync(
            IRequestContext<ReserveInventory> context,
            CancellationToken ct
        )
        {
            var request = context.Request;
            return aggregates.ExecuteAsync(new StockUnit(request.InventoryId),
                inventory => AggregateOutcome.CommitOnSuccess(inventory.Reserve(request.RequestId)), context, ct);
        }
    }

    internal sealed class CompleteOrderReservationHandler(IAggregateExecutor aggregates)
        : IRequestHandler<CompleteOrderReservation>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<CompleteOrderReservation> context, CancellationToken ct)
        {
            var request = context.Request;
            return aggregates.ExecuteAsync(new Order(request.OrderId),
                order => AggregateOutcome.CommitOnSuccess(order.CompleteReservation(request.Outcome)), context, ct);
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
