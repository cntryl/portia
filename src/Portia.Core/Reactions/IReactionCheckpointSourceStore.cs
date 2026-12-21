namespace Cntryl.Portia;

interface IReactionCheckpointSourceStore
{
    ValueTask<DomainEventPosition?> ReadCheckpointSourceAsync(
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    );

    ValueTask SaveAsync(
        CheckpointIdentity identity,
        ProjectionCheckpoint expected,
        ProjectionCheckpoint checkpoint,
        DomainEventPosition source,
        CancellationToken ct
    );
}
