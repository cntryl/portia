namespace Cntryl.Portia.Testing;

/// <summary>Supplies in-memory projection progress for an application test repository.</summary>
/// <remarks>Use a real repository to exercise transactions and rollback.</remarks>
public class InMemoryProjectionStore : IProjectionStore
{
    readonly Dictionary<CheckpointIdentity, ProjectionCheckpoint> _checkpoints = [];

    /// <summary>Creates an empty store for one test.</summary>
    public InMemoryProjectionStore()
    {
    }

    /// <inheritdoc />
    public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
        CheckpointIdentity identity,
        CancellationToken ct = default
    ) =>
        ValueTask.FromResult(_checkpoints.GetValueOrDefault(identity, ProjectionCheckpoint.Start));

    /// <inheritdoc />
    public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult<IProjectionBatch>(new Batch(this, context.Identity));
    }

    sealed class Batch(InMemoryProjectionStore store, CheckpointIdentity identity) : IProjectionBatch
    {
        public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            store._checkpoints[identity] = checkpoint;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
