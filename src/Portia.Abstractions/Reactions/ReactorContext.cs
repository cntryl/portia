using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>The typed view of a reaction's execution, supplied by Portia event dispatch.</summary>
/// <typeparam name="TEvent">The triggering event type.</typeparam>
public sealed class ReactorContext<TEvent> : IReactorContext<TEvent>
    where TEvent : DomainEvent
{
    readonly IExecutionContext _execution;

    /// <summary>Associates a typed event with the actual source and system execution state.</summary>
    /// <param name="ev">The triggering event, which must be the same instance <paramref name="source" /> carries.</param>
    /// <param name="source">The stored record the event was read from.</param>
    /// <param name="execution">The system execution the reaction's effects are attributed to.</param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="ev" /> is not <paramref name="source" />'s own
    ///     event, or <paramref name="execution" /> does not run as a system principal.
    /// </exception>
    public ReactorContext(TEvent ev, DomainEventRecord source, IExecutionContext execution)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(execution);

        if (!ReferenceEquals(ev, source.Event) || execution.CauseId != source.Event.Metadata.EventId)
        {
            throw new ArgumentException("Reaction context must refer to its actual triggering event.", nameof(source));
        }

        // Portia's own execution already holds a private snapshot; reading it avoids copying the
        // principal once per event only to inspect it.

        if (!RequestActor.IsSystem(execution is ReactionExecutionContext reaction
                ? reaction.ActorSnapshot
                : execution.Actor))
        {
            throw new ArgumentException("Reaction execution requires a system principal.", nameof(execution));
        }

        Trigger = ev;
        Source = source;
        _execution = execution;
    }

    /// <inheritdoc />
    public TEvent Trigger { get; }

    /// <inheritdoc />
    public DomainEventRecord Source { get; }

    /// <inheritdoc />
    public ClaimsPrincipal Actor => _execution.Actor;

    /// <inheritdoc />
    public Uuid ExecutionId => _execution.ExecutionId;

    /// <inheritdoc />
    public Uuid CorrelationId => _execution.CorrelationId;

    /// <inheritdoc />
    public Uuid CauseId => _execution.CauseId;

    /// <inheritdoc />
    public DateTimeOffset StartedAt => _execution.StartedAt;

    /// <inheritdoc />
    public Uuid CreateEffectId(string effectName) => _execution is IReactorContext reaction
        ? reaction.CreateEffectId(effectName)
        : throw new InvalidOperationException("Effect IDs require a reactor execution.");
}
