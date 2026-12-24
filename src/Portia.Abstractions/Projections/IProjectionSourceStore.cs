namespace Cntryl.Portia;

/// <summary>Lets Portia verify that a projection's last committed source record still exists before resuming.</summary>
/// <remarks>
///     Implement on a projection store that persists source evidence with each checkpoint. The runner verifies
///     the record once at the start of a resumed pass, before opening a write batch. A missing or changed
///     record prevents the pass from applying events. This verifies the resume record; destructive changes
///     earlier in a wider source can still require verification for individual read models or a rebuild.
/// </remarks>
public interface IProjectionSourceStore : IProjectionStore
{
    /// <summary>Reads the source evidence associated with the specified committed checkpoint in a single snapshot.</summary>
    /// <param name="context">The identity and expected checkpoint being resumed.</param>
    /// <param name="ct">A token that can cancel the read.</param>
    /// <returns>The stored source position, or null when no evidence was committed for that checkpoint.</returns>
    /// <exception cref="ProjectionConcurrencyException">
    ///     The stored checkpoint is no longer the expected one, because another worker saved progress. Returning
    ///     null instead would report lost history.
    /// </exception>
    ValueTask<DomainEventPosition?> ReadCheckpointSourceAsync(ProjectionBatchContext context, CancellationToken ct);

    /// <summary>Stages the last source record in the current projection batch, to commit with its checkpoint.</summary>
    /// <param name="source">The position of the last record processed in the batch.</param>
    /// <param name="ct">A token that can cancel the write.</param>
    ValueTask StageCheckpointSourceAsync(DomainEventPosition source, CancellationToken ct);
}
