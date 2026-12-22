namespace Cntryl.Portia.Tests.Communications.Recovery;

/// <summary>Recovers a tracked send when the send and its outcome record cannot commit together.</summary>
public sealed class ShopReceiptRecoveryTests
{
    static readonly TenantId Tenant = new("shop-test");
    static readonly DateTimeOffset DeliveredAt = DateTimeOffset.UnixEpoch;

    /// <summary>An open attempt found on replay becomes unknown instead of being sent again.</summary>
    [Fact]
    public async Task ShouldRecordUnknownGivenCrashAfterSubmission()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (store, sms, receiptId) = (new CrashingEventStore(), new FakeSmsSender(), Uuid.CreateVersion4());
        await using var app = await RequestAsync(store, sms, receiptId, ct);
        store.CrashBeforeOutcome = true;

        // Act
        var error = await Record.ExceptionAsync(() => RunAsync(app, ct));
        var stopped = await ReadCheckpointAsync(app, ct);
        var replayed = await RunAsync(app, ct);

        // Assert
        Assert.Equal(ProcessorFailureStage.Handling, Assert.IsType<ProcessorFailureException>(error).Stage);
        Assert.Equal(ProjectionCheckpoint.Start, stopped);
        Assert.NotEqual(ProjectionCheckpoint.Start, replayed);
        AssertSubmissions(sms, receiptId, 1);
        await AssertFactsAsync(store, receiptId, ct, Requested(receiptId), Started(), Outcome(SendStatus.Unknown));
    }

    /// <summary>A lost response is recorded as unknown, and a worker that replays the intent does not resend.</summary>
    [Fact]
    public async Task ShouldNotResendGivenUnknownOutcomeAndReplayedIntent()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (store, sms, receiptId) = (new CrashingEventStore(), new FakeSmsSender(), Uuid.CreateVersion4());
        sms.ReturnUnknown();
        await using var app = await RequestAsync(store, sms, receiptId, ct);
        // A second worker over the same history has no checkpoint, so it handles the intent again.
        await using var restarted = CreateFixture(store, sms);

        // Act
        _ = await RunAsync(app, ct);
        var replayed = await RunAsync(restarted, ct);

        // Assert
        Assert.NotEqual(ProjectionCheckpoint.Start, replayed);
        AssertSubmissions(sms, receiptId, 1);
        await AssertFactsAsync(store, receiptId, ct, Requested(receiptId), Started(), Outcome(SendStatus.Unknown));
    }

    /// <summary>A delivery event settles an unknown send once, however often it is delivered.</summary>
    [Fact]
    public async Task ShouldSettleOnceGivenRedeliveredDeliveryEvent()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (store, sms, receiptId) = (new CrashingEventStore(), new FakeSmsSender(), Uuid.CreateVersion4());
        sms.ReturnUnknown();
        await using var app = await RequestAsync(store, sms, receiptId, ct);
        _ = await RunAsync(app, ct);
        var receiver = app.Services.GetRequiredService<IDeliveryEventReceiver>();
        var delivered = new DeliveryEvent(Tenant, CommunicationChannel.Sms, new SendId(receiptId.ToString()),
            DeliveryEventKind.Delivered, DeliveredAt);
        await using var restarted = CreateFixture(store, sms);

        // Act
        await receiver.ReceiveAsync(delivered, ct);
        await receiver.ReceiveAsync(delivered, ct);
        _ = await RunAsync(restarted, ct);

        // Assert
        AssertSubmissions(sms, receiptId, 1);
        await AssertFactsAsync(store, receiptId, ct, Requested(receiptId), Started(), Outcome(SendStatus.Unknown),
            EventAssert.Expect<ReceiptDeliveryConfirmed>(fact =>
                fact.Kind == DeliveryEventKind.Delivered && fact.OccurredAt == DeliveredAt));
    }

    /// <summary>A throttled send stays pending, holds the checkpoint and is retried under the same identity.</summary>
    [Fact]
    public async Task ShouldResendSameSendIdGivenThrottledAttempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (store, sms, receiptId) = (new CrashingEventStore(), new FakeSmsSender(), Uuid.CreateVersion4());
        sms.Throttle();
        await using var app = await RequestAsync(store, sms, receiptId, ct);

        // Act
        var error = await Record.ExceptionAsync(() => RunAsync(app, ct));
        var stopped = await ReadCheckpointAsync(app, ct);
        var retried = await RunAsync(app, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(RequestErrorKind.Unavailable, failure.Error?.Kind);
        Assert.Equal(ProjectionCheckpoint.Start, stopped);
        Assert.NotEqual(ProjectionCheckpoint.Start, retried);
        AssertSubmissions(sms, receiptId, 2);
        await AssertFactsAsync(store, receiptId, ct, Requested(receiptId), Started(), Throttled(), Started(),
            Outcome(SendStatus.Accepted));
    }

    /// <summary>The attempt limit bounds the stream and lets the reactor move on.</summary>
    [Fact]
    public async Task ShouldStopSendingGivenEveryAttemptThrottled()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (store, sms, receiptId) = (new CrashingEventStore(), new FakeSmsSender(), Uuid.CreateVersion4());
        sms.Throttle();
        sms.Throttle();
        sms.Throttle();
        await using var app = await RequestAsync(store, sms, receiptId, ct);

        // Act
        var first = await Record.ExceptionAsync(() => RunAsync(app, ct));
        var second = await Record.ExceptionAsync(() => RunAsync(app, ct));
        var last = await RunAsync(app, ct);

        // Assert
        _ = Assert.IsType<ProcessorFailureException>(first);
        _ = Assert.IsType<ProcessorFailureException>(second);
        Assert.NotEqual(ProjectionCheckpoint.Start, last);
        AssertSubmissions(sms, receiptId, 3);
        await AssertFactsAsync(store, receiptId, ct, Requested(receiptId), Started(), Throttled(), Started(),
            Throttled(), Started(), Throttled());
    }

    static ApplicationFixture CreateFixture(CrashingEventStore store, FakeSmsSender sms) => new(portia =>
    {
        _ = portia.Services.AddSingleton<IEventStore>(store);
        _ = portia.Services.AddSingleton<ISmsSender>(sms);
        _ = portia.AddShopReceipts();
    });

    static async Task<ApplicationFixture> RequestAsync(
        CrashingEventStore store,
        FakeSmsSender sms,
        Uuid receiptId,
        CancellationToken ct
    )
    {
        var app = CreateFixture(store, sms);
        var requested = await app.SendAsync(
            new RequestReceipt(Tenant, receiptId, "+15555550100", Uuid.CreateVersion4()), RequestActor.System, ct);
        Assert.True(requested.IsSuccess);
        return app;
    }

    static Task<ProjectionCheckpoint> RunAsync(ApplicationFixture app, CancellationToken ct) =>
        app.RunProcessorUntilIdleAsync<ReceiptSender>(Tenant, ct).AsTask();

    static ValueTask<ProjectionCheckpoint> ReadCheckpointAsync(ApplicationFixture app, CancellationToken ct) =>
        app.Services.GetRequiredService<IProjectionCheckpointStore>().LoadAsync(
            new CheckpointIdentity("shop-receipt-sender",
                EventStreamPattern.ForPattern(Tenant.Value, ShopReceipt.Area)), ct);

    static void AssertSubmissions(FakeSmsSender sms, Uuid receiptId, int count)
    {
        Assert.Equal(count, sms.Submissions.Count);
        Assert.All(sms.Submissions, submission => Assert.Equal(new SendId(receiptId.ToString()), submission.Id));
    }

    static ValueTask AssertFactsAsync(
        IDomainEventReader events,
        Uuid receiptId,
        CancellationToken ct,
        params EventExpectation[] facts
    ) => EventAssert.StreamAsync(events, ShopReceipt.StreamFor(Tenant, receiptId), facts, ct);

    static EventExpectation Requested(Uuid receiptId) =>
        EventAssert.Expect<ReceiptRequested>(fact => fact.SendId == receiptId.ToString());

    static EventExpectation Started() => EventAssert.Expect<ReceiptAttemptStarted>();

    static EventExpectation Throttled() => EventAssert.Expect<ReceiptAttemptThrottled>();

    static EventExpectation Outcome(SendStatus status) =>
        EventAssert.Expect<ReceiptOutcomeRecorded>(fact => fact.Status == status);

    /// <summary>Stops the worker between the provider's answer and the outcome commit.</summary>
    sealed class CrashingEventStore : IEventStore
    {
        readonly InMemoryEventStore _inner = new();

        internal bool CrashBeforeOutcome { get; set; }

        public ValueTask<EventCursor> GetTailCursorAsync(EventStreamPattern pattern, CancellationToken ct = default) =>
            _inner.GetTailCursorAsync(pattern, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset,
            CancellationToken ct
        ) => _inner.ReadAsync(stream, fromOffset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            CancellationToken ct
        ) => _inner.ReadAsync(pattern, cursor, ct);

        public ValueTask AppendAsync(
            EventStreamAddress stream,
            ulong expectedStreamPosition,
            IReadOnlyList<DomainEvent> events,
            CancellationToken ct = default
        )
        {
            if (CrashBeforeOutcome && events.Any(static fact => fact is ReceiptOutcomeRecorded))
            {
                CrashBeforeOutcome = false;
                throw new IOException("The worker stopped before the outcome committed.");
            }

            return _inner.AppendAsync(stream, expectedStreamPosition, events, ct);
        }
    }
}
