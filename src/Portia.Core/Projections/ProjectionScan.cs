namespace Cntryl.Portia;

// Owned by one workload assignment. Only the store's checkpoint can fence a write.
sealed class ProjectionScan
{
    CheckpointIdentity? _identity;
    ProjectionCheckpoint _committed;
    long _skipped;

    internal ProjectionCheckpoint Position { get; private set; }
    internal DomainEventPosition? Source { get; private set; }
    internal bool Filtered { get; private set; }
    internal bool ReachesLimit(int count) => _skipped + count >= 4_096;

    internal void Resume(CheckpointIdentity identity, ProjectionCheckpoint committed)
    {
        if (_identity == identity && _committed == committed)
            return;

        _identity = identity;
        Committed(committed);
    }

    internal void Skip(ProjectionCheckpoint position, DomainEventPosition source, int count, bool filtered)
    {
        Position = position;
        Source = source;
        Filtered = filtered;
        _skipped += count;
    }

    internal void Committed(ProjectionCheckpoint checkpoint)
    {
        _committed = checkpoint;
        Position = checkpoint;
        Source = null;
        Filtered = false;
        _skipped = 0;
    }
}
