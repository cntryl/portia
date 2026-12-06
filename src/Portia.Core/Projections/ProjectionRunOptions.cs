namespace Cntryl.Portia;

/// <summary>
///     Configures one projector run without changing projector behavior.
/// </summary>
public sealed record ProjectionRunOptions
{
    /// <summary>
    ///     Gets the default projection run options.
    /// </summary>
    public static ProjectionRunOptions Default { get; } = new();

    /// <summary>
    ///     Gets the maximum number of events committed in one batch.
    /// </summary>
    public int MaxBatchSize { get; init; } = 512;

    /// <summary>Gets the maximum number of records enumerated during one processing pass.</summary>
    public int MaxEventsPerPass { get; init; } = 4_096;

    /// <summary>
    ///     Gets the rebuild generation, or null for live processing. Reuse an ID to resume its data and progress.
    /// </summary>
    public string? RebuildId { get; init; }

    /// <summary>Automatically prepares, replays, and activates this positive version using a versioned store.</summary>
    public long? Version { get; init; }

    internal string? GenerationId => Version is { } version ? CheckpointIdentity.VersionId(version) : RebuildId;

    internal ProjectionVersionOwner? VersionOwner { get; init; }

    /// <summary>Rejects invalid batching and generation settings before work starts.</summary>
    /// <exception cref="ArgumentException"><see cref="RebuildId" /> is present but blank or contains NUL or malformed UTF-16 text.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <see cref="MaxBatchSize" /> or <see cref="MaxEventsPerPass" /> is not positive.
    /// </exception>
    public void Validate()
    {
        if (Version is <= 0 || Version is not null && RebuildId is not null)
        {
            throw new ArgumentException("Select a positive projection version or a manual rebuild ID.", nameof(Version));
        }

        if (RebuildId is not null)
        {
            _ = IdentityText.Require(RebuildId, nameof(RebuildId));

            if (RebuildId.StartsWith("version:", StringComparison.Ordinal))
                throw new ArgumentException("Manual rebuild IDs cannot use the automatic version prefix.", nameof(RebuildId));
        }

        if (MaxBatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBatchSize), "Batch size must be greater than zero.");
        }

        if (MaxEventsPerPass <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEventsPerPass),
                "Events per pass must be greater than zero.");
        }
    }
}
