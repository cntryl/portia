namespace Cntryl.Portia;

/// <summary>Optional store evidence about the outcome of a failed projection commit call.</summary>
/// <remarks>Implement on the batch when the store can distinguish a rejected commit from an acknowledged
/// or unconfirmed one. Portia reconciles against the checkpoint when evidence is unavailable.</remarks>
public interface IProjectionCommitEvidence
{
    /// <summary>Gets the outcome established by the store when the commit call failed.</summary>
    ProjectionCommitOutcome CommitOutcome { get; }
}

/// <summary>Describes the store's evidence about an attempted projection commit.</summary>
public enum ProjectionCommitOutcome
{
    /// <summary>The store knows that the batch did not commit.</summary>
    NotCommitted,

    /// <summary>The store acknowledged model changes and checkpoint under its configured write policy.</summary>
    Committed,

    /// <summary>The store could not establish the outcome. Reload the checkpoint before replay.</summary>
    Unconfirmed
}
