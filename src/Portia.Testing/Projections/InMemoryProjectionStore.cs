namespace Cntryl.Portia.Testing;

/// <summary>Supplies in-memory projection progress for an application test repository.</summary>
/// <remarks>
///     Each batch owns its staged application writes. A commit succeeds only from the checkpoint
///     the batch began at.
/// </remarks>
public class InMemoryProjectionStore : IProjectionStore
{
    readonly Dictionary<CheckpointIdentity, ProjectionCheckpoint> _checkpoints = [];
    readonly Lock _gate = new();
    readonly object _writeOwner = new();
    int _openBatches;

    internal Lock BatchGate => _gate;

    /// <summary>Creates an empty store for one test.</summary>
    public InMemoryProjectionStore()
    {
    }

    /// <summary>Stages an application write in the supplied in-memory projection batch.</summary>
    /// <param name="batch">The batch that will commit the write.</param>
    /// <param name="apply">Makes the staged write visible when the batch commits.</param>
    /// <param name="rollback">Undoes the apply callback, including a partial apply, if commit fails.</param>
    /// <exception cref="InvalidOperationException">The supplied batch is closed or belongs to another store.</exception>
    protected internal void StageWrite(ProjectionWriteBatch batch, Action apply, Action rollback)
    {
        ArgumentNullException.ThrowIfNull(apply);
        ArgumentNullException.ThrowIfNull(rollback);

        lock (_gate)
            batch.GetState<Batch>(_writeOwner).Stage(apply, rollback);
    }

    /// <summary>Gets or creates state for reads and writes within the active projection batch.</summary>
    /// <typeparam name="TState">The type that identifies this state within the batch.</typeparam>
    /// <param name="batch">The batch that owns the state.</param>
    /// <param name="create">Creates the state on its first access.</param>
    /// <returns>The state scoped to this batch.</returns>
    /// <exception cref="InvalidOperationException">The supplied batch is closed or belongs to another store.</exception>
    protected internal TState GetBatchState<TState>(ProjectionWriteBatch batch, Func<TState> create) where TState : class
    {
        ArgumentNullException.ThrowIfNull(create);

        lock (_gate)
            return batch.GetState<Batch>(_writeOwner).GetState(create);
    }

    internal ProjectionSnapshot<TValue?> ReadSnapshot<TValue>(CheckpointIdentity identity, Func<TValue?> read)
        where TValue : class
    {
        lock (_gate)
        {
            if (_openBatches != 0)
            {
                throw new InvalidOperationException(
                    "A projection batch is open on this store. Read through the projection write batch while it is open.");
            }

            return new ProjectionSnapshot<TValue?>(read(), identity,
                _checkpoints.GetValueOrDefault(identity, ProjectionCheckpoint.Start), null);
        }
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

        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            var batch = new Batch(this, context, ct);
            _openBatches++;
            return ValueTask.FromResult<IProjectionBatch>(batch);
        }
    }

    sealed class Batch : IProjectionBatch
    {
        readonly InMemoryProjectionStore _store;
        readonly ProjectionBatchContext _context;
        readonly List<(Action Apply, Action Rollback)> _writes = [];
        Dictionary<Type, object>? _state;
        bool _disposed;
        bool _committing;

        public Batch(InMemoryProjectionStore store, ProjectionBatchContext context, CancellationToken ct)
        {
            _store = store;
            _context = context;
            Writes = new ProjectionWriteBatch(context.Identity, store._writeOwner, this, ct);
        }

        public ProjectionWriteBatch Writes { get; }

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
            lock (_store._gate)
            {
                ct.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_committing)
                    throw new InvalidOperationException("This projection batch already attempted to commit.");

                _committing = true;
                Writes.Close();
                var identity = _context.Identity;
                var attempted = 0;

                try
                {
                    if (_store._checkpoints.GetValueOrDefault(identity, ProjectionCheckpoint.Start) != _context.Checkpoint)
                    {
                        throw new ProjectionConcurrencyException(
                            $"Checkpoint for '{identity.ComponentName}' changed since the batch began; reload progress.");
                    }

                    foreach (var write in _writes)
                    {
                        attempted++;
                        write.Apply();
                    }

                    _store._checkpoints[identity] = checkpoint;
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
            lock (_store._gate)
            {
                if (_disposed)
                    return ValueTask.CompletedTask;

                _disposed = true;
                Writes.Close();
                Clear();
                _store._openBatches--;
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
