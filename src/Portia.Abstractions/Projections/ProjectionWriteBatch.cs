namespace Cntryl.Portia;

/// <summary>Gives projection handlers access to writes in one owned batch.</summary>
public sealed class ProjectionWriteBatch
{
    readonly object? _owner;
    readonly CancellationToken _cancellation;
    object? _state;

    internal ProjectionWriteBatch(CheckpointIdentity identity, CancellationToken cancellation = default)
    {
        Identity = identity;
        _cancellation = cancellation;
    }

    /// <summary>Creates write access to the provider state for this batch.</summary>
    /// <param name="identity">The exact stream and generation the batch owns.</param>
    /// <param name="owner">A private token belonging to the store that opened the batch.</param>
    /// <param name="state">The provider's write state for this batch.</param>
    /// <param name="cancellation">Cancels further access to the provider state.</param>
    public ProjectionWriteBatch(CheckpointIdentity identity, object owner, object state, CancellationToken cancellation = default)
        : this(identity, cancellation)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(state);
        _owner = owner;
        _state = state;
    }

    /// <summary>Gets the component, bound stream selector, and optional generation for these writes.</summary>
    public CheckpointIdentity Identity { get; }

    /// <summary>Gets whether the batch writes a rebuild generation.</summary>
    public bool IsRebuild => Identity.RebuildId is not null;

    /// <summary>Gets the supplied table's writer for this batch.</summary>
    public IProjectionTableWriter<TKey, TValue> Writer<TKey, TValue>(IProjectionTable<TKey, TValue> table)
        where TKey : notnull
        where TValue : class
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.Bind(this);
    }

    /// <summary>Resolves the state for this batch using the store's private token.</summary>
    /// <typeparam name="TState">The provider's write state type.</typeparam>
    /// <param name="owner">The token used when this batch opened.</param>
    /// <returns>The state for this batch only.</returns>
    public TState GetState<TState>(object owner) where TState : class
    {
        EnsureOwner(owner);
        _cancellation.ThrowIfCancellationRequested();
        return GetOpenState() as TState
            ?? throw new NotSupportedException("The projection write batch uses different provider state.");
    }

    /// <summary>Ends write access when the store commits or discards the batch.</summary>
    /// <param name="owner">The token used when this batch opened.</param>
    public void Close(object owner)
    {
        EnsureOwner(owner);
        Close();
    }

    internal void Close() => Interlocked.Exchange(ref _state, null);

    internal void EnsureOpen() => _ = GetOpenState();

    object GetOpenState() => Volatile.Read(ref _state)
        ?? throw new ObjectDisposedException(nameof(ProjectionWriteBatch), "The projection write batch is closed.");

    void EnsureOwner(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        if (!ReferenceEquals(owner, _owner))
            throw new ArgumentException("This projection write batch belongs to a different store.", nameof(owner));
    }
}
