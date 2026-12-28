namespace Cntryl.Portia.Testing;

/// <summary>Supplies in-memory projection progress for an application test repository.</summary>
/// <remarks>
///     Concurrent batches can track checkpoints. Scope a repository instance to a single active batch
///     when it stages application writes. A batch commits only from the checkpoint it began at.
/// </remarks>
public class InMemoryProjectionStore : IProjectionStore
{
    readonly Dictionary<CheckpointIdentity, ProjectionCheckpoint> _checkpoints = [];
    readonly Lock _gate = new();
    readonly HashSet<Batch> _active = [];

    /// <summary>Creates an empty store for one test.</summary>
    public InMemoryProjectionStore()
    {
    }

    /// <summary>Stages an application write in the active in-memory projection batch.</summary>
    /// <param name="apply">Makes the staged write visible when the batch commits.</param>
    /// <param name="rollback">Undoes the apply callback, including a partial apply, if commit fails.</param>
    /// <exception cref="InvalidOperationException">There is no single active projection batch.</exception>
    protected void StageWrite(Action apply, Action rollback)
    {
        ArgumentNullException.ThrowIfNull(apply);
        ArgumentNullException.ThrowIfNull(rollback);

        lock (_gate)
            GetActiveBatch().Stage(apply, rollback);
    }

    /// <summary>Gets or creates state for reads and writes within the active projection batch.</summary>
    /// <typeparam name="TState">The type that identifies this state within the batch.</typeparam>
    /// <param name="create">Creates the state on its first access.</param>
    /// <returns>The state scoped to this batch.</returns>
    /// <exception cref="InvalidOperationException">There is no single active projection batch.</exception>
    protected TState GetBatchState<TState>(Func<TState> create) where TState : class
    {
        ArgumentNullException.ThrowIfNull(create);

        lock (_gate)
            return GetActiveBatch().GetState(create);
    }

    Batch GetActiveBatch()
    {
        if (_active.Count != 1)
            throw new InvalidOperationException("Application projection writes require one active batch per repository.");

        // Use the set's value-type enumerator on every read and staged write.
        using var batches = _active.GetEnumerator();
        _ = batches.MoveNext();
        return batches.Current;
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
        ct.ThrowIfCancellationRequested();
        var batch = new Batch(this, context.Identity, context.Checkpoint);

        lock (_gate)
            _ = _active.Add(batch);

        return ValueTask.FromResult<IProjectionBatch>(batch);
    }

    sealed class Batch(InMemoryProjectionStore store, CheckpointIdentity identity, ProjectionCheckpoint expected)
        : IProjectionBatch
    {
        readonly List<(Action Apply, Action Rollback)> _writes = [];
        Dictionary<Type, object>? _state;
        bool _disposed;

        public void Stage(Action apply, Action rollback) => _writes.Add((apply, rollback));

        public TState GetState<TState>(Func<TState> create) where TState : class
        {
            _state ??= [];

            if (_state.TryGetValue(typeof(TState), out var state))
                return (TState)state;

            var created = create();
            _state.Add(typeof(TState), created);
            return created;
        }

        public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            lock (store._gate)
            {
                ct.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (!store._active.Remove(this))
                    throw new InvalidOperationException("This projection batch already attempted to commit.");

                var attempted = 0;

                try
                {
                    if (store._checkpoints.GetValueOrDefault(identity, ProjectionCheckpoint.Start) != expected)
                    {
                        throw new ProjectionConcurrencyException(
                            $"Checkpoint for '{identity.ComponentName}' changed since the batch began; reload progress.");
                    }

                    foreach (var write in _writes)
                    {
                        attempted++;
                        write.Apply();
                    }

                    store._checkpoints[identity] = checkpoint;
                }
                catch (Exception failure)
                {
                    Rollback(attempted, failure);
                    throw;
                }
                finally
                {
                    Clear();
                }
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (store._gate)
            {
                _disposed = true;
                _ = store._active.Remove(this);
                Clear();
            }

            return ValueTask.CompletedTask;
        }

        void Clear()
        {
            _writes.Clear();
            _state = null;
        }

        void Rollback(int attempted, Exception failure)
        {
            List<Exception>? errors = null;

            for (var index = attempted - 1; index >= 0; index--)
            {
                try
                {
                    _writes[index].Rollback();
                }
                catch (Exception error)
                {
                    errors ??= [failure];
                    errors.Add(error);
                }
            }

            if (errors is not null)
                throw new AggregateException("In-memory projection rollback failed.", errors);
        }
    }
}
