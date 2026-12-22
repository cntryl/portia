using System.Globalization;

namespace Cntryl.Portia.Tests.Communications.Recovery;

// A sample application's send tracking: one aggregate per logical send, a reactor that dispatches it,
// and the commands that record what happened.

enum ReceiptStatus
{
    Pending,
    Attempting,
    Unknown,
    Accepted,
    Rejected,
    Confirmed,
    Abandoned
}

[Discriminator("shop.receipt_requested", 1)]
sealed record ReceiptRequested(string SendId, string To) : DomainEvent;

[Discriminator("shop.receipt_attempt_started", 1)]
sealed record ReceiptAttemptStarted : DomainEvent;

[Discriminator("shop.receipt_attempt_throttled", 1)]
sealed record ReceiptAttemptThrottled : DomainEvent;

[Discriminator("shop.receipt_outcome_recorded", 1)]
sealed record ReceiptOutcomeRecorded(SendStatus Status, SendRejectionReason? Reason) : DomainEvent;

[Discriminator("shop.receipt_delivery_confirmed", 1)]
sealed record ReceiptDeliveryConfirmed(DeliveryEventKind Kind, DateTimeOffset OccurredAt) : DomainEvent;

/// <summary>Owns one receipt send. Its stream never exceeds eight facts.</summary>
sealed class ShopReceipt : Aggregate
{
    const int MaximumAttempts = 3;
    ReceiptRequested? _requested;
    ReceiptStatus _status;
    int _attempts;

    public ShopReceipt(TenantId tenant, Uuid id) : base(id, StreamFor(tenant, id))
    {
        On<ReceiptRequested>(requested => _requested = requested);
        On<ReceiptAttemptStarted>(_ =>
        {
            _attempts++;
            _status = ReceiptStatus.Attempting;
        });
        On<ReceiptAttemptThrottled>(_ =>
            _status = _attempts < MaximumAttempts ? ReceiptStatus.Pending : ReceiptStatus.Abandoned);
        On<ReceiptOutcomeRecorded>(outcome => _status = outcome.Status switch
        {
            SendStatus.Accepted => ReceiptStatus.Accepted,
            SendStatus.Rejected => ReceiptStatus.Rejected,
            _ => ReceiptStatus.Unknown
        });
        On<ReceiptDeliveryConfirmed>(_ => _status = ReceiptStatus.Confirmed);
    }

    public const string Area = "receipts";

    public static EventStreamAddress StreamFor(TenantId tenant, Uuid id) => new(tenant.Value, Area, id.ToString());

    public Result Request(string to)
    {
        if (_requested is { } existing)
            return existing.To == to ? Result.Success : RequestError.Conflict("This receipt has another recipient.");

        RaiseEvent(new ReceiptRequested(Id.ToString(), to));
        return Result.Success;
    }

    /// <summary>
    ///     Commits an attempt before the sender is called. An attempt that is already open may have reached the
    ///     provider, so it becomes unknown and is not sent again.
    /// </summary>
    public Result<ReceiptClaim> Claim()
    {
        if (_requested is not { } requested)
            return RequestError.NotFound("The receipt was not requested.");

        var send = _status == ReceiptStatus.Pending;

        if (send)
            RaiseEvent(new ReceiptAttemptStarted());
        else if (_status == ReceiptStatus.Attempting)
            RaiseEvent(new ReceiptOutcomeRecorded(SendStatus.Unknown, null));

        return new ReceiptClaim(send, requested.SendId, requested.To);
    }

    /// <summary>Closes an attempt the provider refused to take. Returns whether another attempt is allowed.</summary>
    public Result<bool> Throttled()
    {
        if (_status == ReceiptStatus.Attempting)
            RaiseEvent(new ReceiptAttemptThrottled());

        return _status == ReceiptStatus.Pending;
    }

    public Result Record(SendStatus status, SendRejectionReason? reason)
    {
        // A delivery event may have settled the send while the sender was still answering.
        if (_status == ReceiptStatus.Attempting)
            RaiseEvent(new ReceiptOutcomeRecorded(status, reason));

        return Result.Success;
    }

    public Result Confirm(DeliveryEventKind kind, DateTimeOffset occurredAt)
    {
        if (_requested is null)
            return RequestError.NotFound("The receipt was not requested.");

        if (_status is not (ReceiptStatus.Confirmed or ReceiptStatus.Rejected))
            RaiseEvent(new ReceiptDeliveryConfirmed(kind, occurredAt));

        return Result.Success;
    }
}

sealed record ReceiptClaim(bool Send, string SendId, string To);

sealed record RequestReceipt(TenantId Tenant, Uuid ReceiptId, string To, Uuid RequestId)
    : IRequest, IIdentifiedRequest, ISystemRequest, ITenantRequest;

sealed record ClaimReceiptAttempt(TenantId Tenant, Uuid ReceiptId, Uuid RequestId)
    : IRequest<ReceiptClaim>, IIdentifiedRequest, ISystemRequest, ITenantRequest;

sealed record ReleaseThrottledReceipt(TenantId Tenant, Uuid ReceiptId, Uuid RequestId)
    : IRequest<bool>, IIdentifiedRequest, ISystemRequest, ITenantRequest;

sealed record RecordReceiptOutcome(
    TenantId Tenant, Uuid ReceiptId, SendStatus Status, SendRejectionReason? Reason, Uuid RequestId
) : IRequest, IIdentifiedRequest, ISystemRequest, ITenantRequest;

sealed record ConfirmReceiptDelivery(
    TenantId Tenant, Uuid ReceiptId, DeliveryEventKind Kind, DateTimeOffset OccurredAt, Uuid RequestId
) : IRequest, IIdentifiedRequest, ISystemRequest, ITenantRequest;

sealed class ReceiptAuthorizer : IRequestAuthorizer<ISystemRequest>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<ISystemRequest> context, CancellationToken ct) =>
        ValueTask.FromResult(RequestActor.IsSystem(context.Actor)
            ? Result.Success
            : Result.Failure(RequestError.Forbidden("Receipts require the system actor.")));
}

sealed class RequestReceiptHandler(IAggregateExecutor aggregates) : IRequestHandler<RequestReceipt>
{
    public ValueTask<Result> HandleAsync(IRequestContext<RequestReceipt> context, CancellationToken ct) =>
        aggregates.ExecuteAsync(new ShopReceipt(context.Request.Tenant, context.Request.ReceiptId),
            receipt => AggregateOutcome.CommitOnSuccess(receipt.Request(context.Request.To)), context, ct);
}

sealed class ClaimReceiptAttemptHandler(IAggregateExecutor aggregates)
    : IRequestHandler<ClaimReceiptAttempt, ReceiptClaim>
{
    public ValueTask<Result<ReceiptClaim>> HandleAsync(
        IRequestContext<ClaimReceiptAttempt> context,
        CancellationToken ct
    ) => aggregates.ExecuteAsync(new ShopReceipt(context.Request.Tenant, context.Request.ReceiptId),
        receipt => AggregateOutcome.CommitOnSuccess(receipt.Claim()), context, ct);
}

sealed class ReleaseThrottledReceiptHandler(IAggregateExecutor aggregates)
    : IRequestHandler<ReleaseThrottledReceipt, bool>
{
    public ValueTask<Result<bool>> HandleAsync(
        IRequestContext<ReleaseThrottledReceipt> context,
        CancellationToken ct
    ) => aggregates.ExecuteAsync(new ShopReceipt(context.Request.Tenant, context.Request.ReceiptId),
        receipt => AggregateOutcome.CommitOnSuccess(receipt.Throttled()), context, ct);
}

sealed class RecordReceiptOutcomeHandler(IAggregateExecutor aggregates) : IRequestHandler<RecordReceiptOutcome>
{
    public ValueTask<Result> HandleAsync(IRequestContext<RecordReceiptOutcome> context, CancellationToken ct) =>
        aggregates.ExecuteAsync(new ShopReceipt(context.Request.Tenant, context.Request.ReceiptId),
            receipt => AggregateOutcome.CommitOnSuccess(
                receipt.Record(context.Request.Status, context.Request.Reason)), context, ct);
}

sealed class ConfirmReceiptDeliveryHandler(IAggregateExecutor aggregates) : IRequestHandler<ConfirmReceiptDelivery>
{
    public ValueTask<Result> HandleAsync(IRequestContext<ConfirmReceiptDelivery> context, CancellationToken ct) =>
        aggregates.ExecuteAsync(new ShopReceipt(context.Request.Tenant, context.Request.ReceiptId),
            receipt => AggregateOutcome.CommitOnSuccess(
                receipt.Confirm(context.Request.Kind, context.Request.OccurredAt)), context, ct);
}

/// <summary>
///     Sends a requested receipt. A failed result leaves the checkpoint in place; the send's business status
///     lives in the aggregate.
/// </summary>
sealed class ReceiptSender(IRequestBus bus, ISmsSender sms) : IReactorHandler<ReceiptRequested>
{
    public async ValueTask<Result> HandleAsync(IReactorContext<ReceiptRequested> context, CancellationToken ct)
    {
        var tenant = new TenantId(context.Source.Stream.Realm);
        var receiptId = context.Trigger.Metadata.AggregateId;
        var claim = await bus.SendAsync(
            new ClaimReceiptAttempt(tenant, receiptId, context.CreateEffectId("claim-receipt")), context, ct);

        if (!claim.IsSuccess)
            return claim.Error;

        if (!claim.Value.Send)
            return Result.Success;

        SendOutcome outcome;

        try
        {
            outcome = await sms.SendAsync(tenant, new SendId(claim.Value.SendId),
                new SmsMessage(claim.Value.To, "Your Shop receipt is ready."), ct);
        }
        catch (SendThrottledException)
        {
            var released = await bus.SendAsync(
                new ReleaseThrottledReceipt(tenant, receiptId, context.CreateEffectId("release-receipt")), context, ct);

            if (!released.IsSuccess)
                return released.Error;

            return released.Value ? RequestError.Unavailable("The provider throttled the receipt.") : Result.Success;
        }

        return await bus.SendAsync(new RecordReceiptOutcome(tenant, receiptId, outcome.Status,
            outcome.RejectionReason, context.CreateEffectId("record-receipt-outcome")), context, ct);
    }
}

/// <summary>Settles a receipt from a verified provider event. A throw makes the source redeliver it.</summary>
sealed class ReceiptDeliveryReceiver(IRequestBus bus) : IDeliveryEventReceiver
{
    public async ValueTask ReceiveAsync(DeliveryEvent deliveryEvent, CancellationToken ct = default)
    {
        var result = await bus.SendAsync(new ConfirmReceiptDelivery(deliveryEvent.Tenant,
                Uuid.Parse(deliveryEvent.Id.Value, CultureInfo.InvariantCulture), deliveryEvent.Kind,
                deliveryEvent.OccurredAt, Uuid.CreateVersion4()), RequestActor.System, ct);

        if (!result.IsSuccess)
            throw new InvalidOperationException($"The delivery event was not recorded: {result.Error.Message}");
    }
}

static class ShopReceiptRegistration
{
    public static PortiaBuilder AddShopReceipts(this PortiaBuilder portia)
    {
        _ = portia.Services.AddScoped<IDeliveryEventReceiver, ReceiptDeliveryReceiver>();
        return portia.AddRequestAuthorizer<ReceiptAuthorizer>(AuthorizationStage.Principal)
            .AddRequestHandler<RequestReceiptHandler>()
            .AddRequestHandler<ClaimReceiptAttemptHandler>()
            .AddRequestHandler<ReleaseThrottledReceiptHandler>()
            .AddRequestHandler<RecordReceiptOutcomeHandler>()
            .AddRequestHandler<ConfirmReceiptDeliveryHandler>()
            .AddReactor<ReceiptSender>("shop-receipt-sender", EventStreamPattern.ForTenant(ShopReceipt.Area));
    }
}
