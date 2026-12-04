namespace Cntryl.Portia.Consumer;

/// <summary>Obtains reader-issued cursors, which consumers must not construct by hand.</summary>
static class EventCursorTestExtensions
{
    /// <summary>Gets the cursor a reader issues after the first <paramref name="count" /> records of a pattern.</summary>
    public static async ValueTask<EventCursor> CursorAfterAsync(
        this IDomainEventReader reader,
        EventStreamPattern pattern,
        int count
    )
    {
        var read = 0;

        await foreach (var record in reader.ReadAsync(pattern, EventCursor.Start, CancellationToken.None))
        {
            if (++read == count)
                return record.NextCursor;
        }

        throw new InvalidOperationException($"Pattern '{pattern}' has {read} records, not {count}.");
    }
}
