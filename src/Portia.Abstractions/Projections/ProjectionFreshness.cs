namespace Cntryl.Portia;

/// <summary>Freshness of the whole selected projection at the time its source was sampled.</summary>
/// <param name="Status">What the source sample established about the captured projection checkpoint.</param>
/// <param name="PendingEvents">The exact unread source-record count, including audits, when known.</param>
/// <param name="PendingEventsLowerBound">The proven minimum unread source-record count, when known.</param>
/// <param name="ObservedAt">When the source sample completed, if available.</param>
public sealed record ProjectionFreshness(
    ProjectionFreshnessStatus Status,
    ulong? PendingEvents,
    ulong? PendingEventsLowerBound,
    DateTimeOffset? ObservedAt);
