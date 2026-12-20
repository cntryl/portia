namespace Cntryl.Portia;

/// <summary>Declares a projector's stable checkpoint name, source, and selected generation for composition.</summary>
public sealed record ProjectorIdentity
{
    /// <summary>Declares a projector from the checkpoint it owns.</summary>
    /// <param name="checkpoint">The projector's durable checkpoint identity.</param>
    public ProjectorIdentity(CheckpointIdentity checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        Checkpoint = checkpoint;
    }

    /// <summary>Declares a projector and its source for live processing.</summary>
    /// <param name="name">The stable checkpoint name.</param>
    /// <param name="source">The streams the projector reads.</param>
    /// <param name="generation">The candidate generation, or null for live processing.</param>
    public ProjectorIdentity(string name, EventStreamPattern source, string? generation = null)
        : this(new CheckpointIdentity(name, source, generation))
    {
    }

    /// <summary>Gets the stable checkpoint name.</summary>
    public string Name => Checkpoint.ComponentName;

    /// <summary>Gets the exact durable identity used by runtimes and stores.</summary>
    public CheckpointIdentity Checkpoint { get; }

    /// <summary>Selects a live or candidate generation of this projector.</summary>
    public ProjectorIdentity ForGeneration(string? generation) => new(Name, Checkpoint.Pattern, generation);

    /// <summary>Selects an automatically managed version of this projector.</summary>
    public ProjectorIdentity ForVersion(long version) =>
        new(CheckpointIdentity.ForVersion(Name, Checkpoint.Pattern, version));

    /// <summary>Binds the declared source to a tenant.</summary>
    public ProjectorIdentity BindTenant(TenantId tenant) => new(Checkpoint.BindTenant(tenant));
}
