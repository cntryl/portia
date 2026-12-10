using System.Diagnostics;

namespace Cntryl.Portia;

sealed record EventAttribution(
    Uuid CorrelationId,
    Uuid CausationId,
    Uuid ExecutionId,
    ActorAttribution Actor,
    string? TraceParent = null,
    string? TraceState = null)
{
    public void Validate(DomainEventMetadata metadata)
    {
        if ((metadata.CorrelationId is { } correlation && correlation != CorrelationId)
            || (metadata.CausationId is { } cause && cause != CausationId)
            || (metadata.ExecutionId is { } execution && execution != ExecutionId)
            || (metadata.Actor is { } actor && actor != Actor))
        {
            throw new InvalidOperationException("Event metadata conflicts with the save execution context.");
        }
    }

    public DomainEventMetadata ApplyTo(DomainEventMetadata metadata) =>
        metadata.CorrelationId == CorrelationId && metadata.CausationId == CausationId &&
        metadata.ExecutionId == ExecutionId && metadata.Actor == Actor &&
        metadata.TraceParent == TraceParent && metadata.TraceState == TraceState
            ? metadata
            : metadata with
            {
                CorrelationId = CorrelationId,
                CausationId = CausationId,
                ExecutionId = ExecutionId,
                Actor = Actor,
                TraceParent = TraceParent,
                TraceState = TraceState
            };

    public static EventAttribution FromContext(IExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var correlation = context.CorrelationId;
        var cause = context.CauseId;
        var execution = context.ExecutionId;
        var trace = Activity.Current;
        return correlation == Uuid.Empty || cause == Uuid.Empty || execution == Uuid.Empty
            ? throw new ArgumentException("Execution, correlation, and cause identities cannot be empty.",
                nameof(context))
            : new EventAttribution(correlation, cause, execution, ActorAttribution.FromPrincipal(context.Actor),
                trace?.Id, trace?.TraceStateString);
    }
}
