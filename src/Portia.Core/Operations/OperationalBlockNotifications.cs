namespace Cntryl.Portia;

/// <summary>Receives durable block lifecycle notifications with at-least-once delivery.</summary>
public interface IOperationalBlockObserver
{
    /// <summary>Observes a recorded block. Deduplicate effects using the recorded delivery ID.</summary>
    ValueTask BlockRecordedAsync(OperationalBlockNotice notice, CancellationToken ct);

    /// <summary>Observes removal of a block. Deduplicate effects using the cleared delivery ID.</summary>
    ValueTask BlockClearedAsync(OperationalBlockNotice notice, OperationalBlockClearance clearance, CancellationToken ct);
}

/// <summary>The lifecycle event delivered for a block.</summary>
public enum OperationalBlockEvent
{
    /// <summary>The block was durably recorded.</summary>
    Recorded,

    /// <summary>The block was durably cleared.</summary>
    Cleared
}

/// <summary>Stable idempotency key for one lifecycle event of an exact block.</summary>
public sealed record OperationalBlockDeliveryId(
    OperationalTarget Target, Guid AttemptId, long FailureRevision, OperationalBlockEvent Event);

/// <summary>Evidence captured when an exact workload became blocked.</summary>
public sealed record OperationalBlockNotice(
    OperationalTarget Target,
    string ProcessorKind,
    Guid AttemptId,
    long FailureRevision,
    DateTimeOffset BlockedAt,
    string? FailureStage,
    string? FailureKind,
    OperationalFailureDetail? FailureDetail)
{
    /// <summary>Gets the idempotency key for the indicated lifecycle event.</summary>
    public OperationalBlockDeliveryId DeliveryId(OperationalBlockEvent kind) => new(Target, AttemptId, FailureRevision, kind);
}

/// <summary>Describes why a block was removed and identifies the associated recovery plan, if any.</summary>
public sealed record OperationalBlockClearance(OperationalBlockClearanceReason Reason, Guid? RepairPlanId = null);

/// <summary>The journal transition that removed a block.</summary>
public enum OperationalBlockClearanceReason
{
    /// <summary>Processing of the approved repair unit was confirmed.</summary>
    ConfirmedRepair,

    /// <summary>An approved resume removed the block.</summary>
    ApprovedResume,

    /// <summary>A new owner scheduled an interrupted repair unit for replay.</summary>
    InterruptedRepairScheduledForReplay,

    /// <summary>The original block ceased to be current.</summary>
    Superseded
}

/// <summary>Delivery backlog for an exact operational scope.</summary>
public sealed record OperationalNotificationHealth(int Pending, int Retrying, DateTimeOffset? OldestPendingAt);

interface IOperationalNotificationHealthStore
{
    ValueTask<OperationalNotificationHealth?> ReadNotificationHealthAsync(OperationalScope scope, CancellationToken ct);
}
