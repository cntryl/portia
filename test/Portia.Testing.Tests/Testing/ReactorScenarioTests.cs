namespace Cntryl.Portia;

/// <summary>
///     Verifies <see cref="ReactorScenario" /> runs a reactor over given events through Portia's real runner and
///     records the requests it sent, so reactor tests need no event-store seeding or hand-written request bus.
/// </summary>
public sealed partial class ReactorScenarioTests
{
    /// <summary>A scenario cannot run twice and record the same effects again.</summary>
    [Fact]
    public async Task ShouldRejectRunGivenScenarioAlreadyRan()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var scenario = new ReactorScenario().Given(new UserCreated(Uuid.CreateVersion4()));
        void Configure(PortiaBuilder builder) => builder.AddReactor<WelcomeReactor>("welcome", WelcomeReactor.Source);
        await scenario.RunAsync<WelcomeReactor>(Configure, ct);

        // Act
        var error = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeReactor>(Configure, ct));

        // Assert
        Assert.Contains("once", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.Single(scenario.SentRequests);
    }

    /// <summary>A run refused for missing registration leaves the scenario able to run once composed.</summary>
    [Fact]
    public async Task ShouldRunGivenRegistrationCorrectedAfterRejectedRun()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var scenario = new ReactorScenario().Given(new UserCreated(Uuid.CreateVersion4()));
        _ = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeReactor>(static _ => { }, ct));

        // Act
        var error = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeReactor>(
            static builder => builder.AddReactor<WelcomeReactor>("welcome", WelcomeReactor.Source), ct));

        // Assert
        Assert.Null(error);
        _ = Assert.Single(scenario.SentRequests);
    }

    /// <summary>Exercises a typed handler through its registration and records its application request.</summary>
    [Fact]
    public async Task ShouldRecordEffectGivenRegisteredHandler()
    {
        // Arrange
        var user = Uuid.CreateVersion4();
        var scenario = new ReactorScenario(new TenantId("tenant-a")).Given(new UserCreated(user));
        var ct = TestContext.Current.CancellationToken;

        // Act
        await scenario.RunAsync<WelcomeHandler>(portia =>
            portia.AddReactor<WelcomeHandler>("welcome", EventStreamPattern.ForTenant("users")), ct);

        // Assert
        Assert.Equal(new SendWelcomeEmail(user), Assert.Single(scenario.SentRequests));
    }

    internal sealed class WelcomeHandler(IRequestBus requests) : IReactorHandler<UserCreated>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<UserCreated> context, CancellationToken ct) =>
            requests.SendAsync(new SendWelcomeEmail(context.Trigger.UserId), context, ct);
    }

    /// <summary>Invalid source history is rejected before any matching record can dispatch an effect.</summary>
    [Fact]
    public async Task ShouldDispatchNothingGivenCommittedRecordOutsideReactorPattern()
    {
        // Arrange
        var tenant = new TenantId("team");
        var pattern = EventStreamPattern.ForTenant("users");
        var correct = new EventStreamAddress(tenant.Value, "users", "one");
        var incorrect = new EventStreamAddress(tenant.Value, "other", "two");
        var scenario = new ReactorScenario(tenant).GivenRecords(CreateRecord(correct), CreateRecord(incorrect));
        var ct = TestContext.Current.CancellationToken;

        // Act
        var failure = await Record.ExceptionAsync(() =>
            scenario.RunAsync<WelcomeHandler>(builder => builder.AddReactor<WelcomeHandler>("welcome", pattern), ct));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains(incorrect.ToString(), error.Message, StringComparison.Ordinal);
        Assert.Contains(pattern.BindTenant(tenant).ToString(), error.Message, StringComparison.Ordinal);
        Assert.Empty(scenario.SentRequests);

        static DomainEventRecord CreateRecord(EventStreamAddress stream) => new(stream,
            DomainEventSeed.Attach(new UserCreated(Uuid.CreateVersion4()), Uuid.CreateVersion4(), 1), 0, EventCursor.Start);
    }

    /// <summary>Replay keeps the effect and its causal identity while recording a new dispatch attempt.</summary>
    [Fact]
    public async Task ShouldRecordDispatchIdentityGivenReplayOfCommittedEvent()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var user = Uuid.CreateVersion4();
        var correlation = Uuid.CreateVersion4();
        var trigger = new UserCreated(user);
        trigger.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), user, 1, DateTimeOffset.UtcNow, correlation));
        var first = new ReactorScenario().Given(trigger);
        var replay = new ReactorScenario().Given(trigger);
        static void Configure(PortiaBuilder builder) => builder.AddReactor<ReplayWelcomeReactor>(
            "replay-welcome", EventStreamPattern.ForPattern("test", "users"));

        // Act
        await first.RunAsync<ReplayWelcomeReactor>(Configure, ct);
        await replay.RunAsync<ReplayWelcomeReactor>(Configure, ct);

        // Assert
        var original = Assert.Single(first.SentDispatches);
        var repeated = Assert.Single(replay.SentDispatches);
        var effect = Assert.IsType<ReplayWelcomeEmail>(original.Request);
        Assert.Equal(user, effect.UserId);
        Assert.Equal(effect, repeated.Request);
        Assert.Equal(effect.RequestId, original.Context.RequestId);
        Assert.Equal(original.Context.Metadata, repeated.Context.Metadata);
        Assert.Equal(trigger.Metadata.EventId, original.Context.CausationId);
        Assert.Equal(correlation, original.Context.CorrelationId);
        Assert.True(RequestActor.IsSystem(original.Context.Actor));
        Assert.True(RequestActor.IsSystem(repeated.Context.Actor));
        Assert.NotEqual(original.Context.ExecutionId, repeated.Context.ExecutionId);
    }

    internal sealed record ReplayWelcomeEmail(Uuid RequestId, Uuid UserId) : IRequest, IIdentifiedRequest;

    internal sealed class ReplayWelcomeReactor(IRequestBus requests) : IReactorHandler<UserCreated>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<UserCreated> context, CancellationToken ct) =>
            requests.SendAsync(
                new ReplayWelcomeEmail(context.CreateEffectId("send-welcome"), context.Trigger.UserId), context, ct);
    }

    /// <summary>Finite histories drain beyond the runtime pass budget without gaps or duplicate effects.</summary>
    [Theory]
    [InlineData(4097)]
    [InlineData(8193)]
    public async Task ShouldDrainHistoryGivenBoundedPasses(int count)
    {
        // Arrange
        var ids = Enumerable.Range(0, count).Select(_ => Uuid.CreateVersion4()).ToArray();
        var scenario = new ReactorScenario().Given(ids.Select(id => (DomainEvent)new UserCreated(id)).ToArray());
        var handler = new WelcomeReactor(scenario.Requests);
        var reactor = WelcomeReactor.Create(handler);

        // Act
        await scenario.RunAsync(reactor, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ids.Select(id => (IRequestBase)new SendWelcomeEmail(id)), scenario.SentRequests);
    }

    /// <summary>Each given event reaches the reactor, and every request it sends is recorded in order.</summary>
    [Fact]
    public async Task ShouldRecordRequestsSentForEachGivenEvent()
    {
        // Arrange
        var scenario = new ReactorScenario();
        var handler = new WelcomeReactor(scenario.Requests);
        var reactor = WelcomeReactor.Create(handler);
        var first = Uuid.CreateVersion4();
        var second = Uuid.CreateVersion4();

        // Act
        await scenario.Given(new UserCreated(first), new UserCreated(second)).RunAsync(reactor, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal<IRequestBase>([new SendWelcomeEmail(first), new SendWelcomeEmail(second)],
            scenario.SentRequests);
    }

    /// <summary>Events from different aggregates are delivered in the order they were given.</summary>
    [Fact]
    public async Task ShouldDeliverEventsFromSeveralAggregatesInGivenOrder()
    {
        // Arrange
        var first = Uuid.CreateVersion4();
        var second = Uuid.CreateVersion4();
        var scenario = new ReactorScenario().Given(
            DomainEventSeed.Attach(new UserCreated(first), Uuid.CreateVersion4(), 1),
            DomainEventSeed.Attach(new UserCreated(second), Uuid.CreateVersion4(), 1),
            new UserCreated(first));

        // Act
        await scenario.RunAsync(WelcomeReactor.Create(new WelcomeReactor(scenario.Requests)), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal<IRequestBase>(
            [new SendWelcomeEmail(first), new SendWelcomeEmail(second), new SendWelcomeEmail(first)],
            scenario.SentRequests);
    }

    /// <summary>A request that expects a result returns the value scripted for it and is recorded.</summary>
    [Fact]
    public async Task ShouldReturnScriptedValueGivenResultRequest()
    {
        // Arrange
        var scenario = new ReactorScenario().RespondTo<GetValue, int>(Result<int>.Success(5));

        // Act
        var result = await scenario.Requests.SendAsync(new GetValue(), RequestActor.System, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(5, result.Value);
        Assert.Equal<IRequestBase>([new GetValue()], scenario.SentRequests);
    }

    /// <summary>
    ///     A result request with nothing scripted names the missing script, because no value can be invented
    ///     for it.
    /// </summary>
    [Fact]
    public async Task ShouldNameMissingScriptGivenUnscriptedResultRequest()
    {
        // Arrange
        var scenario = new ReactorScenario();

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await scenario.Requests.SendAsync(new GetValue(), RequestActor.System, ct: TestContext.Current.CancellationToken));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains(nameof(ReactorScenario.RespondTo), error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(GetValue), error.Message, StringComparison.Ordinal);
    }

    /// <summary>An exact request script takes precedence over a default for its result type.</summary>
    [Theory]
    [InlineData(false, 42)]
    [InlineData(true, 5)]
    public async Task ShouldResolveExplicitTypedDefaultGivenUnscriptedRequest(bool exact, int expected)
    {
        // Arrange
        var scenario = new ReactorScenario().RespondByDefault<int>(Result<int>.Success(42));

        if (exact)
            _ = scenario.RespondTo<GetValue, int>(Result<int>.Success(5));

        // Act

        var result = await scenario.Requests.SendAsync(new GetValue(), RequestActor.System, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expected, result.Value);
    }

    /// <summary>The two unary shapes expose only their shared request base for constraints.</summary>
    [Theory]
    [InlineData(typeof(IRequest))]
    [InlineData(typeof(IRequest<int>))]
    public void ShouldExposeOnlySharedRequestBaseGivenUnaryShapes(Type shape)
    {
        // Arrange
        var requestShape = shape;

        // Act
        var contracts = requestShape.GetInterfaces();

        // Assert
        Assert.Equal([typeof(IRequestBase)], contracts);
    }

    /// <summary>Discarding a typed result preserves the same failure and dispatch evidence.</summary>
    [Fact]
    public async Task ShouldPreserveDispatchEvidenceGivenTypedFailureWithoutValue()
    {
        // Arrange
        var error = RequestError.Conflict("Participant unavailable.");
        var scenario = new ReactorScenario().RespondTo<GetValue, int>(Result<int>.Failure(error));
        var request = new GetValue();

        // Act
        var result = (await scenario.Requests.SendAsync(request, RequestActor.System, ct: TestContext.Current.CancellationToken))
            .WithoutValue();

        // Assert
        Assert.Same(error, result.Error);
        Assert.Equal<IRequestBase>([request], scenario.SentRequests);
    }

    /// <summary>A stream request yields the items scripted for it.</summary>
    [Fact]
    public async Task ShouldYieldScriptedItemsGivenStreamRequest()
    {
        // Arrange
        var scenario = new ReactorScenario().RespondToStream<GuardedSequence, int>(1, 2, 3);
        var request = new GuardedSequence();
        var context = scenario.Requests.CreateContext(RequestActor.System);

        // Act
        var items = await scenario.Requests.DispatchStreamAsync(request, context, TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal([1, 2, 3], items);
        var dispatch = Assert.Single(scenario.SentDispatches);
        Assert.Same(request, dispatch.Request);
        Assert.Same(context, dispatch.Context);
    }

    /// <summary>
    ///     Asking the scenario bus to authorize reports a scripted denial rather than approving a request
    ///     whose authorization it never ran.
    /// </summary>
    [Fact]
    public async Task ShouldReportScriptedDenialGivenAuthorizationAsked()
    {
        // Arrange
        var scenario = new ReactorScenario().RespondTo<SendWelcomeEmail>(RequestError.Forbidden("not allowed"));
        var request = new SendWelcomeEmail(Uuid.CreateVersion4());

        // Act
        var result = await scenario.Requests.AuthorizeAsync(request,
            scenario.Requests.CreateContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Forbidden, result.Error.Kind);
    }

    /// <summary>A scripted failure surfaces as the reaction failure the runner would retry.</summary>
    [Fact]
    public async Task ShouldFailReactionGivenScriptedRequestFailure()
    {
        // Arrange
        var scenario = new ReactorScenario()
            .Given(new UserCreated(Uuid.CreateVersion4()))
            .RespondTo<SendWelcomeEmail>(
                Result.Failure(new RequestError(RequestErrorKind.Conflict, "already welcomed")));

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await scenario.RunAsync(WelcomeReactor.Create(new WelcomeReactor(scenario.Requests)), TestContext.Current.CancellationToken));

        // Assert
        var error = Assert.IsType<ProcessorFailureException>(exception);
        Assert.Equal(RequestErrorKind.Conflict, error.Error!.Kind);
        _ = Assert.Single(scenario.SentRequests);
    }

    /// <summary>
    ///     Scripting an abstract request type is rejected, because responses match the request's exact type and
    ///     such a script would silently never apply.
    /// </summary>
    [Fact]
    public void ShouldRejectScriptGivenNonConcreteRequestType()
    {
        // Arrange
        var scenario = new ReactorScenario();

        // Act
        var exception = Record.Exception(() => scenario.RespondTo<IRequest>(Result.Success));

        // Assert
        _ = Assert.IsType<ArgumentException>(exception);
    }

    /// <summary>A tenant-scoped reactor requires an explicit tenant.</summary>
    [Fact]
    public async Task ShouldRejectRunGivenTenantMissing()
    {
        // Arrange
        var scenario = new ReactorScenario().Given(new UserCreated(Uuid.CreateVersion4()));

        // Act
        var error = await Record.ExceptionAsync(() => scenario.RunAsync<WelcomeHandler>(builder =>
            builder.AddReactor<WelcomeHandler>("welcome", EventStreamPattern.ForTenant("users")),
            TestContext.Current.CancellationToken));

        // Assert
        Assert.Contains("explicit tenant", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.Empty(scenario.SentRequests);
    }

    /// <summary>A caller-selected tenant binds the reactor and supplies matching event streams.</summary>
    [Fact]
    public async Task ShouldRunReactorGivenChosenTenant()
    {
        // Arrange
        var tenant = new TenantId(Uuid.CreateVersion4().ToString());
        var user = Uuid.CreateVersion4();
        var scenario = new ReactorScenario(tenant).Given(new UserCreated(user));
        var handler = new WelcomeReactor(scenario.Requests);
        var reactor = WelcomeReactor.Create(handler, source: EventStreamPattern.ForTenant("users"));

        // Act
        await scenario.RunAsync(reactor, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(tenant.Value, reactor.Pattern.Realm);
        Assert.Equal(tenant.Value, handler.LastStreamRealm);
        Assert.Equal<IRequestBase>([new SendWelcomeEmail(user)], scenario.SentRequests);
    }

    /// <summary>The optional tenant cannot be the uninitialized value of the tenant struct.</summary>
    [Fact]
    public void ShouldRejectScenarioGivenUninitializedTenant()
    {
        // Arrange
        var tenant = default(TenantId);

        // Act
        var exception = Record.Exception(() => new ReactorScenario(tenant));

        // Assert
        _ = Assert.IsAssignableFrom<ArgumentException>(exception);
    }

    /// <summary>A chosen stream resource reaches the reactor alongside scripted command responses.</summary>
    [Fact]
    public async Task ShouldDeliverChosenResourceGivenStreamResource()
    {
        // Arrange
        var first = Uuid.CreateVersion4();
        var second = Uuid.CreateVersion4();
        var scenario = new ReactorScenario()
            .Given("owner-a.record-1", new UserCreated(first))
            .Given("owner-b.record-2", new UserCreated(second))
            .RespondTo<SendWelcomeEmail>(Result.Success);
        var handler = new WelcomeReactor(scenario.Requests);
        var reactor = WelcomeReactor.Create(handler);

        // Act
        await scenario.RunAsync(reactor, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["owner-a.record-1", "owner-b.record-2"], handler.StreamResources);
        Assert.Equal<IRequestBase>([new SendWelcomeEmail(first), new SendWelcomeEmail(second)],
            scenario.SentRequests);
    }

    /// <summary>
    ///     A chosen resource the reactor's pattern excludes is rejected, because the reactor would silently never
    ///     receive those events.
    /// </summary>
    [Fact]
    public async Task ShouldRejectRunGivenResourceOutsidePattern()
    {
        // Arrange
        var scenario = new ReactorScenario().Given("other", new UserCreated(Uuid.CreateVersion4()));
        var handler = new WelcomeReactor(scenario.Requests);
        var reactor = WelcomeReactor.Create(handler, source: EventStreamPattern.ForPattern("test", "users", "one"));

        // Act
        var exception = await Record.ExceptionAsync(() => scenario.RunAsync(reactor, TestContext.Current.CancellationToken));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("'other'", error.Message, StringComparison.Ordinal);
        Assert.Empty(scenario.SentRequests);
    }

    /// <summary>Seeded events reach the reactor with the metadata the test attached.</summary>
    [Fact]
    public async Task ShouldDeliverEventsUnchangedGivenSeededEvents()
    {
        // Arrange
        var eventId = Uuid.CreateVersion4();
        var scenario = new ReactorScenario()
            .Given(DomainEventSeed.Attach(new UserCreated(Uuid.CreateVersion4()), Uuid.CreateVersion4(), 1,
                eventId: eventId));
        var handler = new WelcomeReactor(scenario.Requests);
        var reactor = WelcomeReactor.Create(handler);

        // Act
        await scenario.RunAsync(reactor, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(eventId, handler.LastEventId);
    }

    /// <summary>Registered reactors receive each aggregate's versions in delivery order.</summary>
    [Fact]
    public async Task ShouldNumberEventsPerAggregateGivenInterleavedHistories()
    {
        // Arrange
        var a = Uuid.CreateVersion4();
        var b = Uuid.CreateVersion4();
        var a1 = new UserCreated(Uuid.CreateVersion4());
        var b1 = new UserCreated(Uuid.CreateVersion4());
        var a2 = new UserCreated(Uuid.CreateVersion4());
        var scenario = new ReactorScenario().Given(a, a1).Given(b, b1).Given(a, a2);

        // Act
        await scenario.RunAsync<WelcomeHandler>(builder =>
            builder.AddReactor<WelcomeHandler>("welcome", EventStreamPattern.ForPattern("test", "users")),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal([(a, 1UL), (b, 1UL), (a, 2UL)],
            new[] { a1, b1, a2 }.Select(ev => (ev.Metadata.AggregateId, ev.Metadata.AggregateVersion)));
        Assert.Equal<IRequestBase>([new SendWelcomeEmail(a1.UserId), new SendWelcomeEmail(b1.UserId), new SendWelcomeEmail(a2.UserId)],
            scenario.SentRequests);
    }

    /// <summary>A retry reloads the store and redelivers the batch only when its save did not commit.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldResumeFromCommittedProgressGivenCheckpointSaveFailure(bool commitBeforeFailure)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var first = Uuid.CreateVersion4();
        var second = Uuid.CreateVersion4();
        var third = Uuid.CreateVersion4();
        var fourth = Uuid.CreateVersion4();
        var aggregate = Uuid.CreateVersion4();
        var checkpoints = new FaultingCheckpointStore(commitBeforeFailure);
        var requests = new ScenarioRequestBus();
        var handler = new WelcomeReactor(requests);
        var reactor = WelcomeReactor.Create(handler, checkpoints, EventStreamPattern.ForPattern("resume", "users"));
        var identity = new CheckpointIdentity(reactor.Name, reactor.Pattern);
        var store = new InMemoryEventStore();
        await store.AppendAsync(new EventStreamAddress("resume", "users", aggregate.ToString()), 0,
            [DomainEventSeed.Attach(new UserCreated(first), aggregate, 1),
                DomainEventSeed.Attach(new UserCreated(second), aggregate, 2),
                DomainEventSeed.Attach(new UserCreated(third), aggregate, 3),
                DomainEventSeed.Attach(new UserCreated(fourth), aggregate, 4)], ct);
        var runner = new ReactorRunner(store);
        var expected = commitBeforeFailure ? new[] { first, second, third, fourth } : [first, second, third, fourth, third, fourth];
        var expectedCursor = await store.CursorAfterAsync(reactor.Pattern, commitBeforeFailure ? 4 : 2);

        // Act
        var exception = await Record.ExceptionAsync(() => runner.RunAsync(reactor, ProjectionCheckpoint.Start, 2, ct).AsTask());
        var committed = await checkpoints.LoadAsync(identity, ct);
        _ = await runner.RunAsync(reactor, committed, 2, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(exception);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.True(failure.CommitOutcomeUnknown);
        Assert.Same(checkpoints.Failure, failure.InnerException);
        Assert.Equal(expectedCursor, committed.Cursor);
        Assert.Equal(expected.Select(id => (IRequestBase)new SendWelcomeEmail(id)), requests.Sent);
    }

    sealed class FaultingCheckpointStore(bool commitBeforeFailure)
        : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        readonly InMemoryProjectionCheckpointStore _inner = new();
        int _attempts;

        public IOException Failure { get; } = new("Checkpoint save did not acknowledge completion.");

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            _inner.LoadAsync(identity, ct);

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
            throw new InvalidOperationException("Reactor progress must be saved conditionally.");

        public async ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            var fail = ++_attempts == 2;

            if (!fail || commitBeforeFailure)
                await ((IConditionalProjectionCheckpointStore)_inner).SaveAsync(identity, expected, checkpoint, ct);

            if (fail)
                throw Failure;
        }
    }
}
