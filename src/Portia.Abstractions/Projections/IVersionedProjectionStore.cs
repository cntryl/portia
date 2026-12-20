namespace Cntryl.Portia;

/// <summary>Defines automatic projection preparation and publication for a store with native write fencing.</summary>
/// <remarks>
/// A provider must fence writes in the transaction that commits the projection and its checkpoint.
/// Publication must verify the exact prepared generation, current ownership, committed checkpoint,
/// and retained source evidence before the provider makes the generation visible to readers.
/// </remarks>
public interface IVersionedProjectionStore
{
    /// <summary>Gets the rebuild strategy enforced by the provider.</summary>
    ProjectionRebuildStrategy RebuildStrategy { get; }

    /// <summary>Gets the model shape declared by this store, if it serves versioned projections.</summary>
    long? ModelVersion { get; }

    /// <summary>Rejects a projection generation that the store cannot write.</summary>
    void ValidateVersion(long? version);

    /// <summary>Claims the exact generation and establishes or reloads its durable replay target.</summary>
    ValueTask PrepareVersionAsync(
        CheckpointIdentity identity,
        long version,
        ProjectionVersionOwner owner,
        IDomainEventReader source,
        CancellationToken ct
    );

    /// <summary>Publishes the ready generation or confirms a prior publication for the same fenced build.</summary>
    /// <param name="checkpoint">The checkpoint that the runner observed after replay.</param>
    /// <param name="sourceDrained">Whether replay reached the end of the available source in this pass.</param>
    /// <param name="ct">Cancels activation.</param>
    ValueTask ActivateVersionAsync(ProjectionCheckpoint checkpoint, bool sourceDrained, CancellationToken ct);
}

/// <summary>Carries the stable identity and attempted fence for one projection ownership lifetime.</summary>
/// <remarks>Retain the same instance when retrying an uncertain claim. A provider must reject an attempted fence superseded by another claim.</remarks>
public sealed class ProjectionVersionOwner
{
    /// <summary>Gets the identity of this owner.</summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");

    internal Func<Func<ValueTask>, ValueTask>? PrepareSeparately { get; set; }
    internal Action? ReportSchemaConflict { get; set; }

    /// <summary>Gets or sets the provider's attempted fence for this claim.</summary>
    /// <remarks>Set it before the durable claim may commit so an unknown reply can be retried as the same attempt.</remarks>
    public long? Fence { get; set; }
}

/// <summary>Describes a source that captures finite replay targets and refuses gaps during replay from the origin.</summary>
public interface IProjectionRebuildSource : IDomainEventCursorComparer
{
    /// <summary>Captures the current retained replay target, using the origin for an empty source.</summary>
    ValueTask<EventCursor> CaptureRebuildTargetAsync(EventStreamPattern pattern, CancellationToken ct);

    /// <summary>Reads evidence for a captured target, returning null only at the origin.</summary>
    /// <remarks>A missing nonempty target must be rejected.</remarks>
    ValueTask<DomainEventPosition?> ReadRebuildTargetAsync(EventStreamPattern pattern, EventCursor target, CancellationToken ct);
}
