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

    internal ProjectionVersionOwner? VersionOwner { get; init; }
    internal Func<bool>? ShouldYield { get; init; }
    internal Action<string>? ObserveStage { get; init; }
    internal Action? RecordProgress { get; init; }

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
