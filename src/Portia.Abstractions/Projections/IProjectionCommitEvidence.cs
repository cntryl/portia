namespace Cntryl.Portia;

// Provider evidence after CommitAsync fails. Stores without evidence use conservative reconciliation.
interface IProjectionCommitEvidence
{
    ProjectionCommitOutcome CommitOutcome { get; }
}

enum ProjectionCommitOutcome
{
    NotCommitted,
    Committed,
    Unconfirmed
}
