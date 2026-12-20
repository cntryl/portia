namespace Cntryl.Portia;

/// <summary>Declares a projector's stable checkpoint name, source, and selected generation for composition.</summary>
public sealed record ProjectorIdentity
{
    /// <summary>Declares a projector from the checkpoint it owns, using side-by-side rebuilding for automatic versions.</summary>
    /// <param name="checkpoint">The projector's durable checkpoint identity.</param>
    public ProjectorIdentity(CheckpointIdentity checkpoint) : this(checkpoint, null)
    {
    }

    /// <summary>Declares a projector and selects its automatic rebuild strategy.</summary>
    /// <param name="checkpoint">The projector's durable checkpoint identity.</param>
    /// <param name="rebuildStrategy">The versioned rebuild strategy. Versioned declarations default to side by side.</param>
    public ProjectorIdentity(CheckpointIdentity checkpoint, ProjectionRebuildStrategy? rebuildStrategy)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        if (rebuildStrategy is { } strategy && (!Enum.IsDefined(strategy) || checkpoint.Version is null))
        {
            throw new ArgumentException("Select a defined rebuild strategy for an automatic generation.", nameof(rebuildStrategy));
        }

        Checkpoint = checkpoint;
        RebuildStrategy = checkpoint.Version is null ? null : rebuildStrategy ?? ProjectionRebuildStrategy.SideBySide;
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

    /// <summary>Gets the rebuild strategy for an automatic generation.</summary>
    public ProjectionRebuildStrategy? RebuildStrategy { get; }

    /// <summary>Selects a live or candidate generation of this projector.</summary>
    public ProjectorIdentity ForGeneration(string? generation) => new(Name, Checkpoint.Pattern, generation);

    /// <summary>Selects an automatically managed version of this projector.</summary>
    public ProjectorIdentity ForVersion(long version, ProjectionRebuildStrategy strategy = ProjectionRebuildStrategy.SideBySide) =>
        new(CheckpointIdentity.ForVersion(Name, Checkpoint.Pattern, version), strategy);

    /// <summary>Binds the declared source to a tenant.</summary>
    public ProjectorIdentity BindTenant(TenantId tenant) => new(Checkpoint.BindTenant(tenant), RebuildStrategy);
}
