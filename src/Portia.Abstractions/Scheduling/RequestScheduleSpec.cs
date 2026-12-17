namespace Cntryl.Portia;

/// <summary>
///     Describes when and how a scheduled request fires, independent of which scheduling
///     technology (Fitz, or anything else) carries it.
/// </summary>
/// <param name="Cron">The cron expression describing when the request fires.</param>
/// <param name="DeliveryMode">How the request is delivered when it fires.</param>
public sealed record RequestScheduleSpec(
    string Cron,
    RequestScheduleDeliveryMode DeliveryMode = RequestScheduleDeliveryMode.One)
{
    /// <summary>Hands each firing to the application's queue handoff. Requires single delivery and a queuable request.</summary>
    public bool EnqueueOnFiring { get; init; }

    internal void ValidateQueueHandoff(IRequest request)
    {
        if (EnqueueOnFiring && (DeliveryMode != RequestScheduleDeliveryMode.One || request is not IQueuable))
            throw new ArgumentException("Queue handoff requires single delivery and a queuable request.");
    }
}
