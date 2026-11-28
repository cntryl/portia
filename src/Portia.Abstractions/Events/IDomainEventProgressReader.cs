namespace Cntryl.Portia;

/// <summary>Observes source progress relative to a processor's authoritative committed checkpoint.</summary>
/// <remarks>
///     This optional reader capability interprets its own opaque cursors. Observations do not advance
///     checkpoints or establish business outcomes, and may be followed immediately by new appends.
/// </remarks>
public interface IDomainEventProgressReader
{
    /// <summary>Samples source progress after a committed position in one bound pattern.</summary>
    /// <param name="pattern">The exact bound source pattern used by the processor.</param>
    /// <param name="position">The committed cursor issued by this reader for that pattern.</param>
    /// <param name="ct">Cancels the observation.</param>
    /// <returns>
    ///     A sampled source position and backlog. Individual measurements may be unknown; see
    ///     <see cref="EventStreamProgress" /> for the meaning of each result field.
    /// </returns>
    /// <remarks>
    ///     A null <see cref="EventStreamProgress.SourcePosition" /> means that this observation did not
    ///     establish a source position. Use <see cref="IDomainEventReader.GetTailCursorAsync" /> when a
    ///     tail cursor is required instead of treating this optional measurement as one.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="pattern" /> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pattern" /> is an unbound tenant template.</exception>
    /// <exception cref="InvalidEventCursorException"><paramref name="position" /> cannot be interpreted by this reader.</exception>
    /// <exception cref="OperationCanceledException">The observation is canceled.</exception>
    ValueTask<EventStreamProgress> GetProgressAsync(
        EventStreamPattern pattern,
        EventCursor position,
        CancellationToken ct = default
    );
}
