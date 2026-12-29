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
    ///     Saves trailing unhandled events at the end of every projector pass. Enable this when
    ///     readers require a durable checkpoint at the physical source tail even without model changes.
    /// </summary>
    public bool CheckpointSkippedEvents { get; init; }

    internal ProjectionScan? Scan { get; init; }
    internal bool FlushSkipped { get; init; }
    internal ProjectionVersionOwner? VersionOwner { get; init; }
    internal Func<bool>? ShouldYield { get; init; }
    internal Action<string>? ObserveStage { get; init; }
    internal Action? RecordProgress { get; init; }
    internal Func<bool>? Abandoning { get; init; }

    // The registered limit, when host pressure or recovery has set a different MaxBatchSize for this pass.
    internal int? ConfiguredBatchSize { get; init; }

    // How long the pass waited for admission, reported on its first batch's span.
    internal TimeSpan? AdmissionWait { get; init; }

    // Cancelled when another worker can already own this processor, so a stopping pass must not save for it.
    internal CancellationToken OwnershipLost { get; init; }

    // A bounded fixture can still complete version activation on an empty source after spending its event budget.
    internal bool CheckIdle { get; init; }

    /// <summary>Rejects invalid batching settings before work starts.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <see cref="MaxBatchSize" /> or <see cref="MaxEventsPerPass" /> is not positive.
    /// </exception>
    public void Validate()
    {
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
