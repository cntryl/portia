namespace Cntryl.Portia;

/// <summary>The model and source evidence captured from one committed Cassie projection state.</summary>
/// <typeparam name="TRow">The materialized application row.</typeparam>
public sealed class CassieProjectionSnapshot<TRow> where TRow : class
{
    internal CassieProjectionSnapshot(CheckpointIdentity identity, TRow? model, ProjectionCheckpoint checkpoint, DomainEventPosition? source)
    {
        Identity = identity;
        Model = model;
        Checkpoint = checkpoint;
        Source = source;
    }

    /// <summary>Gets the versioned projection identity used by the read.</summary>
    public CheckpointIdentity Identity { get; }

    /// <summary>Gets the model, or null when the key was absent.</summary>
    public TRow? Model { get; }

    /// <summary>Gets the checkpoint from the same committed state as the model.</summary>
    public ProjectionCheckpoint Checkpoint { get; }

    /// <summary>Gets the applied source event when the checkpoint has evidence.</summary>
    public DomainEventPosition? Source { get; }
}
