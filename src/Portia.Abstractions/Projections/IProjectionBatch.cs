namespace Cntryl.Portia;

/// <summary>
///     Owns an atomic projection unit of work. Disposal releases resources and discards uncommitted
///     work; it must never commit. Implementations enforce checkpoint concurrency.
/// </summary>
public interface IProjectionBatch : IAsyncDisposable
{
    /// <summary>Gets an optional store-defined session for use by projection handlers during this batch.</summary>
    /// <remarks>Expose only operations that can participate in the batch. Portia owns commit and disposal.</remarks>
    object? Session => null;

    /// <summary>
    ///     Atomically commits repository changes and the next checkpoint. A failed response can be
    ///     ambiguous: the next attempt must reload authoritative progress before applying events again.
    /// </summary>
    /// <param name="checkpoint">The progress recorded atomically with the batch's data changes.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A task that completes when the store acknowledges the commit under its configured durability policy.</returns>
    /// <remarks>The acknowledgement and recovery guarantees are provided by the selected store. Implement
    /// <see cref="IProjectionCommitEvidence" /> when the store can report the outcome after a commit error.</remarks>
    /// <exception cref="ProjectionConcurrencyException">The checkpoint conflicts with a concurrent writer.</exception>
    ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default);
}
