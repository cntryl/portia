namespace Cntryl.Portia.Testing;

/// <summary>Supplies in-memory projection progress for an application test repository.</summary>
/// <remarks>
///     Safe to share across concurrent workloads. A batch commits only from the checkpoint it began at,
///     so a stale or duplicate batch raises <see cref="ProjectionConcurrencyException" />. Projection data
///     written by a derived repository is not rolled back; use a real repository to exercise rollback.
/// </remarks>
public class InMemoryProjectionStore : IProjectionStore
{
    readonly Dictionary<CheckpointIdentity, ProjectionCheckpoint> _checkpoints = [];
    readonly Lock _gate = new();

    /// <summary>Creates an empty store for one test.</summary>
    public InMemoryProjectionStore()
    {
    }

    /// <inheritdoc />
    public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
        CheckpointIdentity identity,
        CancellationToken ct = default
    )
    {
        lock (_gate)
            return ValueTask.FromResult(_checkpoints.GetValueOrDefault(identity, ProjectionCheckpoint.Start));
    }

    /// <inheritdoc />
    public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult<IProjectionBatch>(new Batch(this, context.Identity, context.Checkpoint));
    }

    sealed class Batch(InMemoryProjectionStore store, CheckpointIdentity identity, ProjectionCheckpoint expected)
        : IProjectionBatch
    {
        bool _disposed;
        bool _committed;

        public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            lock (store._gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_committed)
                    throw new InvalidOperationException("This projection batch has already committed.");

                if (store._checkpoints.GetValueOrDefault(identity, ProjectionCheckpoint.Start) != expected)
                {
                    throw new ProjectionConcurrencyException(
                        $"Checkpoint for '{identity.ComponentName}' changed since the batch began; reload progress.");
                }

                store._checkpoints[identity] = checkpoint;
                _committed = true;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (store._gate)
                _disposed = true;

            return ValueTask.CompletedTask;
        }
    }
}
