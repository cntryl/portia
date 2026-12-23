namespace Cntryl.Portia;

/// <summary>Reports how one worker's ownership of a workload partition ends.</summary>
/// <param name="stopping">Cancelled when the partition's work must stop, for any reason.</param>
/// <param name="lost">
///     Cancelled when ownership ended without this worker releasing it. Leave the default for a coordinator that
///     cannot lose ownership.
/// </param>
public sealed class WorkloadOwnership(CancellationToken stopping, CancellationToken lost = default)
{
    /// <summary>Gets the token cancelled when the partition's work must stop, for any reason.</summary>
    public CancellationToken Stopping { get; } = stopping;

    /// <summary>
    ///     Gets the token cancelled when ownership ended without this worker releasing it. Another worker can then
    ///     already be running the partition, so work that is stopping must not save progress for it.
    /// </summary>
    public CancellationToken Lost { get; } = lost;
}
