namespace Cntryl.Portia;

/// <summary>
///     Describes the event-sourcing identity and causal context of a domain event.
/// </summary>
/// <param name="EventId">The globally unique identity of the event.</param>
/// <param name="AggregateId">The identity of the aggregate associated with the event.</param>
/// <param name="AggregateVersion">The aggregate version associated with the event.</param>
/// <param name="OccurredOn">The UTC time at which the event occurred.</param>
/// <param name="CorrelationId">The optional identity shared by a correlated operation.</param>
/// <param name="CausationId">The optional identity of the message that caused the event.</param>
/// <param name="IsAudit">
///     Whether the event records an audit without changing aggregate state. Missing stored values
///     default to false.
/// </param>
public sealed record DomainEventMetadata(
    Uuid EventId,
    Uuid AggregateId,
    ulong AggregateVersion,
    DateTimeOffset OccurredOn,
    Uuid? CorrelationId = null,
    Uuid? CausationId = null,
    bool IsAudit = false)
{
    /// <summary>Gets the execution that produced this event, when attribution was supplied at save.</summary>
    public Uuid? ExecutionId { get; init; }

    /// <summary>Gets the stable producing actor, without credentials or claims.</summary>
    public ActorAttribution? Actor { get; init; }

    /// <summary>Gets the W3C trace parent stored with the event, when trace capture is available.</summary>
    public string? TraceParent { get; init; }

    /// <summary>Gets the optional W3C trace state stored with the event.</summary>
    public string? TraceState { get; init; }
}
