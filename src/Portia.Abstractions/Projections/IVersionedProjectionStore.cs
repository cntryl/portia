namespace Cntryl.Portia;

// Only providers that fence native writes and verify activation against their own checkpoint
// participate in automatic promotion.
interface IVersionedProjectionStore
{
    void ValidateVersion(long? version);

    // A rebuilding version needs durable progress through its captured target before activation.
    bool ActivationPending { get; }

    ValueTask PrepareVersionAsync(
        CheckpointIdentity identity,
        long version,
        ProjectionVersionOwner owner,
        IDomainEventReader source,
        CancellationToken ct
    );

    ValueTask ActivateVersionAsync(ProjectionCheckpoint checkpoint, bool sourceDrained, CancellationToken ct);
}

// Lives for the ownership callback. An owner that attempted a claim may only retry that claim.
sealed class ProjectionVersionOwner
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    internal Func<Func<ValueTask>, ValueTask>? PrepareSeparately { get; set; }
    internal Action? ReportSchemaConflict { get; set; }
    public long? Fence { get; set; }
}

// A source that supplies a durable finite end and refuses gaps while replaying from Start.
interface IProjectionRebuildSource : IDomainEventCursorComparer
{
    ValueTask<EventCursor> CaptureRebuildTargetAsync(EventStreamPattern pattern, CancellationToken ct);
}
