namespace Cntryl.Portia;

// Evidence written by filtered reads on a store that also accepts older cursor-only checkpoints.
interface IFilteredProjectionCheckpointStore
{
    ValueTask<DomainEventPosition?> ReadFilteredCheckpointAsync(ProjectionBatchContext context, CancellationToken ct);

    ValueTask StageFilteredCheckpointAsync(ProjectionCheckpoint checkpoint, DomainEventPosition source, CancellationToken ct);
}
