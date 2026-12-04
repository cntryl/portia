namespace Cntryl.Portia;

/// <summary>
///     Reads ordered domain events from durable streams.
/// </summary>
public interface IDomainEventReader
{
    /// <summary>
    ///     Reads committed records from an inclusive physical stream offset, including audits.
    /// </summary>
    /// <param name="stream">The aggregate stream identity.</param>
    /// <param name="fromOffset">The first inclusive physical resource offset to read.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>
    ///     An asynchronous sequence of committed records in ascending resource-offset order. Enumeration
    ///     may yield records before a later source, integrity, or cancellation failure.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="stream" /> is null.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="InvalidOperationException">The reader detects a gap or inconsistent source record.</exception>
    IAsyncEnumerable<DomainEventRecord> ReadAsync(
        EventStreamAddress stream,
        ulong fromOffset,
        CancellationToken ct
    );

    /// <summary>Reads only the committed record at an exact physical resource offset, including audits.</summary>
    /// <param name="stream">The concrete source stream.</param>
    /// <param name="offset">The zero-based resource offset.</param>
    /// <param name="ct">A token that can cancel the lookup.</param>
    /// <returns>The record, or null if that offset is absent from the source.</returns>
    /// <remarks>Providers with a bounded lookup should override the replay-based default.</remarks>
    async ValueTask<DomainEventRecord?> ReadRecordAsync(
        EventStreamAddress stream,
        ulong offset,
        CancellationToken ct
    )
    {
        await using var records = ReadAsync(stream, offset, ct).GetAsyncEnumerator(ct);
        return await records.MoveNextAsync().ConfigureAwait(false)
               && records.Current.Stream == stream && records.Current.ResourceOffset == offset
            ? records.Current
            : null;
    }

    /// <summary>
    ///     Reads events selected by a pattern from an opaque scope cursor.
    /// </summary>
    /// <param name="pattern">The bound realm, area, or resource stream pattern.</param>
    /// <param name="cursor">The cursor returned by this reader for this pattern, or <see cref="EventCursor.Start" />.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>
    ///     An asynchronous sequence of records with concrete source streams and checkpointable next cursors.
    ///     Enumeration may yield records before a later source, integrity, or cancellation failure.
    /// </returns>
    /// <remarks>
    ///     Cursors are opaque and must be passed unchanged to a reader of the same event data with the same
    ///     pattern. A reader raises <see cref="InvalidEventCursorException" /> for a cursor that is malformed,
    ///     issued by another kind of reader or for another pattern, or positioned before retained history or
    ///     beyond the current tail. A token check is raised when the read is requested; a retention check can
    ///     be raised during enumeration. A reader cannot tell a cursor from another deployment of the same
    ///     backend with the same pattern apart from its own unless the position is outside its history.
    ///     Catch <see cref="InvalidEventCursorException" /> to resynchronize; other source, data, and provider
    ///     failures are not cursor rejection.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="pattern" /> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pattern" /> is an unbound tenant template.</exception>
    /// <exception cref="InvalidEventCursorException"><paramref name="cursor" /> cannot be interpreted by this reader.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="InvalidOperationException">The reader detects a gap or inconsistent source record.</exception>
    IAsyncEnumerable<DomainEventRecord> ReadAsync(
        EventStreamPattern pattern,
        EventCursor cursor,
        CancellationToken ct
    );

    /// <summary>Gets a cursor at the current tail of a bound source pattern.</summary>
    /// <param name="pattern">The bound realm, area, or resource stream pattern.</param>
    /// <param name="ct">A token that can cancel tail discovery.</param>
    /// <returns>
    ///     The cursor immediately after the records returned from this pattern at the time the read reaches
    ///     its end, or <see cref="EventCursor.Start" /> when it returns no records.
    /// </returns>
    /// <remarks>
    ///     The cursor is a snapshot; later appends may be beyond it. The default implementation reads the
    ///     pattern from the beginning and can enumerate its full history. Readers with a source-native tail
    ///     position should override this method. The result does not establish that retained history is intact
    ///     or that an application has processed any event.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="pattern" /> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pattern" /> is an unbound tenant template.</exception>
    /// <exception cref="OperationCanceledException">Tail discovery is canceled.</exception>
    /// <exception cref="InvalidOperationException">The reader detects a gap or inconsistent source record.</exception>
    async ValueTask<EventCursor> GetTailCursorAsync(
        EventStreamPattern pattern,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (pattern.IsTenantTemplate)
            throw new ArgumentException("Bind the source pattern's tenant before reading its tail.", nameof(pattern));

        var tail = EventCursor.Start;

        await foreach (var record in ReadAsync(pattern, EventCursor.Start, ct).ConfigureAwait(false))
            tail = record.NextCursor;

        return tail;
    }
}
