namespace Cntryl.Portia;

// Simulates a source that reuses a physical position without invalidating the pattern cursor.
sealed class ReusedOffsetReader(InMemoryEventStore events, DomainEvent replacement) : IDomainEventReader
{
    public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
        events.ReadAsync(stream, fromOffset, ct);

    public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
        events.ReadAsync(pattern, cursor, ct);

    public async ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct)
    {
        var record = await events.ReadRecordAsync(stream, offset, ct);
        return record is not null && offset + 1 == replacement.Metadata.AggregateVersion
            ? record with { Event = replacement }
            : record;
    }
}
