namespace Cntryl.Portia;

/// <summary>Describes an execution and the request or event responsible for its new effects.</summary>
public interface IExecutionContext
{
    /// <summary>Gets the immutable actor evidence shared by this execution.</summary>
    RequestActorView Actor { get; }

    /// <summary>Gets this execution's unique identity.</summary>
    Uuid ExecutionId { get; }

    /// <summary>Gets the identity shared by causally related work.</summary>
    Uuid CorrelationId { get; }

    /// <summary>Gets the current request or triggering event identity, used as the cause of new effects.</summary>
    Uuid CauseId { get; }

    /// <summary>Gets the receiver's UTC execution start time.</summary>
    DateTimeOffset StartedAt { get; }
}
