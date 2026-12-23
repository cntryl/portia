using System;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Accounts.Ports;
using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Microsoft.Extensions.Configuration;

namespace Acme.Accounts.Core.Tests;

/// <summary>Shows how an application records a receipt backed by the exact committed posting.</summary>
public sealed class PostingReceiptTests
{
    const string ReactorName = "posting-receipts";
    static readonly TenantId Tenant = new("receipts-test");
    static readonly CheckpointIdentity Identity = new(ReactorName,
        EventStreamPattern.ForPattern(Tenant.Value, AccountsPortiaExtensions.StreamArea));

    /// <summary>The reaction records the committed amount and advances through its source.</summary>
    [Fact]
    public async Task ShouldCommitReceiptGivenCommittedPosting()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new ReceiptTestStore();
        await using var app = CreateFixture(store);
        var posting = await PostAsync(app, store, ct);
        var expected = new ProjectionCheckpoint(await store.GetTailCursorAsync(Identity.Pattern, ct));

        // Act
        var checkpoint = await app.RunProcessorUntilIdleAsync<PostingReceiptReactor>(Tenant, ct);

        // Assert
        Assert.Equal(1UL, posting.ResourceOffset);
        Assert.Equal(2UL, posting.Event.Metadata.AggregateVersion);
        Assert.Equal(DomainEventPosition.FromRecord(posting), Assert.Single(store.Lookups));
        var transaction = Assert.IsType<TransactionPosted>(posting.Event);
        await EventAssert.StreamAsync(store, ReceiptStream(posting), [EventAssert.Expect<PostingReceiptRecorded>(receipt =>
            receipt.Source == DomainEventPosition.FromRecord(posting) && receipt.AccountId == transaction.AccountId &&
            receipt.AmountCents == 125 && receipt.Metadata.CorrelationId == transaction.Metadata.CorrelationId)], ct);
        Assert.Equal(expected, checkpoint);
        Assert.Equal(checkpoint, await ReadCheckpointAsync(app, ct));
    }

    /// <summary>Only a system request with matching posting evidence can write a receipt.</summary>
    [Theory]
    [InlineData("actor", RequestErrorKind.Forbidden)]
    [InlineData("tenant", RequestErrorKind.Validation)]
    [InlineData("stream", RequestErrorKind.Validation)]
    [InlineData("causation", RequestErrorKind.Validation)]
    [InlineData("account", RequestErrorKind.Conflict)]
    public async Task ShouldRefuseReceiptGivenInvalidRequest(string change, RequestErrorKind kind)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new ReceiptTestStore();
        await using var app = CreateFixture(store);
        var posting = await PostAsync(app, store, ct);
        var trigger = Assert.IsType<TransactionPosted>(posting.Event);
        var request = new RecordPostingReceipt(Tenant, trigger.AccountId, trigger.Metadata.AggregateId,
            DomainEventPosition.FromRecord(posting), Uuid.CreateVersion4());
        request = change switch
        {
            "tenant" => request with { Tenant = new TenantId("other-tenant") },
            "stream" => request with { TransactionId = Uuid.CreateVersion4() },
            "account" => request with { AccountId = Uuid.CreateVersion4() },
            _ => request
        };
        var actor = change == "actor"
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "account-user")], "test"))
            : RequestActor.System;
        var causation = change == "causation" ? Uuid.CreateVersion4() : trigger.Metadata.EventId;
        var bus = app.Services.GetRequiredService<IRequestBus>();
        var context = bus.CreateContext(actor, new RequestMetadata(request.RequestId, Uuid.CreateVersion4(), causation));

        // Act
        var result = await bus.DispatchAsync(request, context, ct);

        // Assert
        Assert.Equal(kind, result.Error?.Kind);
        Assert.Equal(change == "account" ? 1 : 0, store.Lookups.Count);
        await EventAssert.StreamAsync(store, PostingReceipt.StreamFor(request.Tenant, request.TransactionId), [], ct);
        await EventAssert.StreamAsync(store, ReceiptStream(posting), [], ct);
        Assert.Equal(ProjectionCheckpoint.Start, await ReadCheckpointAsync(app, ct));
    }

    /// <summary>Even the same physical offset cannot prove a different event.</summary>
    [Fact]
    public async Task ShouldKeepReceiptPendingGivenReusedSourceOffset()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new ReceiptTestStore();
        await using var app = CreateFixture(store);
        var posting = await PostAsync(app, store, ct);
        var original = Assert.IsType<TransactionPosted>(posting.Event);
        var replacement = DomainEventSeed.Attach(new TransactionPosted(original.AccountId, original.AmountCents),
            original.Metadata.AggregateId, original.Metadata.AggregateVersion);
        store.Evidence = record => record with { Event = replacement };

        // Act
        var error = await Record.ExceptionAsync(() => app.RunProcessorUntilIdleAsync<PostingReceiptReactor>(Tenant, ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
        Assert.Equal(RequestErrorKind.Conflict, failure.Error?.Kind);
        Assert.False(failure.IsTransient);
        Assert.Equal(DomainEventPosition.FromRecord(posting), Assert.Single(store.Lookups));
        await EventAssert.StreamAsync(store, ReceiptStream(posting), [], ct);
        Assert.Equal(await CheckpointBeforeAsync(store, posting, ct), await ReadCheckpointAsync(app, ct));
    }

    /// <summary>Replay resolves missing evidence and ambiguous receipt commits through the same command.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldCommitReceiptOnceGivenIncompleteFirstReaction(bool loseCommitAcknowledgment)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new ReceiptTestStore();
        await using var app = CreateFixture(store);
        var posting = await PostAsync(app, store, ct);
        var expected = new ProjectionCheckpoint(await store.GetTailCursorAsync(Identity.Pattern, ct));
        store.DropCommitAcknowledgment = loseCommitAcknowledgment;
        store.Evidence = loseCommitAcknowledgment ? null : _ => null;

        // Act
        var error = await Record.ExceptionAsync(() => app.RunProcessorUntilIdleAsync<PostingReceiptReactor>(Tenant, ct).AsTask());
        var failedCheckpoint = await ReadCheckpointAsync(app, ct);
        var firstReceipt = await store.ReadStoredRecordAsync(ReceiptStream(posting), 0, ct);
        store.Evidence = null;
        var replayed = await app.RunProcessorUntilIdleAsync<PostingReceiptReactor>(Tenant, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
        Assert.True(failure.IsTransient);
        Assert.Equal(await CheckpointBeforeAsync(store, posting, ct), failedCheckpoint);
        Assert.Equal(expected, replayed);
        Assert.Equal(replayed, await ReadCheckpointAsync(app, ct));
        Assert.Equal([DomainEventPosition.FromRecord(posting), DomainEventPosition.FromRecord(posting)], store.Lookups);

        if (loseCommitAcknowledgment)
        {
            Assert.IsType<EventStreamCommitUnknownException>(failure.InnerException);
            _ = Assert.IsType<PostingReceiptRecorded>(firstReceipt?.Event);
        }
        else
        {
            Assert.Equal(RequestErrorKind.Unavailable, failure.Error?.Kind);
            Assert.Null(firstReceipt);
        }

        await EventAssert.StreamAsync(store, ReceiptStream(posting), [EventAssert.Expect<PostingReceiptRecorded>(receipt =>
            receipt.AmountCents == 125 && (firstReceipt is null || receipt.Metadata.EventId == firstReceipt.Event.Metadata.EventId))], ct);
    }

    static ApplicationFixture CreateFixture(ReceiptTestStore store) => new(builder =>
    {
        _ = builder.Services.AddSingleton<IEventStore>(store);
        _ = builder.Services.AddSingleton<IAccountReadRepository>(new InMemoryAccountRepository(Tenant, null));
        _ = builder.AddAccountsFeature(Tenant, new ConfigurationBuilder().Build()).AddTransactionsFeature()
            .AddRequestAuthorizer<RecordPostingReceiptAuthorizer>(AuthorizationStage.Principal)
            .AddRequestHandler<RecordPostingReceiptHandler>()
            .AddReactor<PostingReceiptReactor>(ReactorName, EventStreamPattern.ForTenant(AccountsPortiaExtensions.StreamArea));
    });

    static async ValueTask<DomainEventRecord> PostAsync(
        ApplicationFixture app,
        ReceiptTestStore store,
        CancellationToken ct
    )
    {
        var account = Uuid.CreateVersion4();
        var transaction = Uuid.CreateVersion4();
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new DepositFunds(Tenant, account, 125, transaction), RequestActor.System, ct)).IsSuccess);

        await foreach (var record in store.ReadAsync(Identity.Pattern, EventCursor.Start, ct))
        {
            if (record.Event is TransactionPosted && record.Event.Metadata.AggregateId == transaction)
                return record;
        }

        throw new InvalidOperationException("The deposit did not commit a posting.");
    }

    // Progress stops just before the posting whose reaction failed, so only that posting replays.
    static async ValueTask<ProjectionCheckpoint> CheckpointBeforeAsync(
        ReceiptTestStore store,
        DomainEventRecord posting,
        CancellationToken ct
    )
    {
        var checkpoint = ProjectionCheckpoint.Start;

        await foreach (var record in store.ReadAsync(Identity.Pattern, EventCursor.Start, ct))
        {
            if (record.Event.Metadata.EventId == posting.Event.Metadata.EventId)
                return checkpoint;

            checkpoint = new ProjectionCheckpoint(record.NextCursor);
        }

        throw new InvalidOperationException("The posting is missing from its source.");
    }

    static EventStreamAddress ReceiptStream(DomainEventRecord posting) =>
        PostingReceipt.StreamFor(Tenant, posting.Event.Metadata.AggregateId);

    static ValueTask<ProjectionCheckpoint> ReadCheckpointAsync(ApplicationFixture app, CancellationToken ct) =>
        app.Services.GetRequiredService<IProjectionCheckpointStore>().LoadAsync(Identity, ct);

    internal sealed record RecordPostingReceipt(
        TenantId Tenant, Uuid AccountId, Uuid TransactionId, DomainEventPosition Source, Uuid RequestId
    ) : IRequest, IIdentifiedRequest, ISystemRequest, ITenantRequest;

    internal sealed class PostingReceiptReactor(IRequestBus bus) : IReactorHandler<TransactionPosted>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<TransactionPosted> context, CancellationToken ct) =>
            bus.SendAsync(new RecordPostingReceipt(new TenantId(context.Source.Stream.Realm),
                context.Trigger.AccountId, context.Trigger.Metadata.AggregateId, DomainEventPosition.FromRecord(context.Source),
                context.CreateEffectId("record-posting-receipt")), context, ct);
    }

    internal sealed class RecordPostingReceiptHandler(
        IAccountTenantScope tenants,
        IDomainEventReader events,
        IAggregateExecutor aggregates
    ) : IRequestHandler<RecordPostingReceipt>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<RecordPostingReceipt> context, CancellationToken ct)
        {
            var request = context.Request;
            var source = request.Source;

            if (!tenants.Serves(request.Tenant) || request.TransactionId == Uuid.Empty
                || source.Stream != Transaction.StreamFor(request.Tenant, request.TransactionId)
                || source.EventId == Uuid.Empty || context.CausationId != source.EventId)
            {
                return RequestError.Validation("The receipt must identify the transaction event that caused the request.");
            }

            var record = await events.ReadRecordAsync(source.Stream, source.Offset, ct);

            if (record is null)
                return RequestError.Unavailable("The posting evidence is unavailable.");

            if (record.Stream != source.Stream || record.ResourceOffset != source.Offset
                || record.Event is not TransactionPosted posted || posted.Metadata.EventId != source.EventId
                || posted.Metadata.AggregateId != request.TransactionId || posted.AccountId != request.AccountId)
            {
                return RequestError.Conflict("The committed record does not match the posting evidence.");
            }

            return await aggregates.ExecuteAsync(new PostingReceipt(request.Tenant, request.TransactionId),
                receipt => AggregateOutcome.CommitOnSuccess(receipt.Record(posted.AccountId, posted.AmountCents, source)),
                context, ct);
        }
    }

    internal sealed class RecordPostingReceiptAuthorizer : IRequestAuthorizer<ISystemRequest>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<ISystemRequest> context, CancellationToken ct) =>
            ValueTask.FromResult(RequestActor.IsSystem(context.Actor)
                ? Result.Success
                : Result.Failure(RequestError.Forbidden("Posting receipts require the system actor.")));
    }

    [Discriminator("receipts.posting_receipt_recorded", 1)]
    internal sealed record PostingReceiptRecorded(Uuid AccountId, long AmountCents, DomainEventPosition Source) : DomainEvent;

    sealed class PostingReceipt : Aggregate
    {
        public const string Area = "receipts";
        PostingReceiptRecorded? _recorded;

        public PostingReceipt(TenantId tenant, Uuid transactionId) : base(transactionId, StreamFor(tenant, transactionId)) =>
            On<PostingReceiptRecorded>(receipt => _recorded = receipt);

        public static EventStreamAddress StreamFor(TenantId tenant, Uuid transactionId) =>
            new(tenant.Value, Area, transactionId.ToString());

        public Result Record(Uuid accountId, long amountCents, DomainEventPosition source)
        {
            if (_recorded is { } existing)
            {
                return existing.AccountId == accountId && existing.AmountCents == amountCents && existing.Source == source
                    ? Result.Success
                    : RequestError.Conflict("This transaction already has a different receipt.");
            }

            RaiseEvent(new PostingReceiptRecorded(accountId, amountCents, source));
            return Result.Success;
        }
    }

    sealed class ReceiptTestStore : IEventStore
    {
        readonly InMemoryEventStore _inner = new();

        internal Func<DomainEventRecord, DomainEventRecord?>? Evidence { get; set; }
        internal bool DropCommitAcknowledgment { get; set; }
        internal List<DomainEventPosition> Lookups { get; } = [];

        public ValueTask<EventCursor> GetTailCursorAsync(EventStreamPattern pattern, CancellationToken ct = default) =>
            _inner.GetTailCursorAsync(pattern, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            _inner.ReadAsync(stream, fromOffset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            _inner.ReadAsync(pattern, cursor, ct);

        public async ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct)
        {
            var record = await _inner.ReadRecordAsync(stream, offset, ct);

            if (record is null)
                return null;

            Lookups.Add(DomainEventPosition.FromRecord(record));
            return Evidence is { } change ? change(record) : record;
        }

        internal ValueTask<DomainEventRecord?> ReadStoredRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct) =>
            _inner.ReadRecordAsync(stream, offset, ct);

        public async ValueTask AppendAsync(
            EventStreamAddress stream,
            ulong expectedStreamPosition,
            IReadOnlyList<DomainEvent> events,
            CancellationToken ct = default
        )
        {
            await _inner.AppendAsync(stream, expectedStreamPosition, events, ct);

            if (stream.Area == PostingReceipt.Area && DropCommitAcknowledgment)
            {
                DropCommitAcknowledgment = false;
                throw new EventStreamCommitUnknownException("The receipt response was lost.", new TimeoutException());
            }
        }
    }
}
