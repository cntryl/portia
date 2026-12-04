namespace Cntryl.Portia;

/// <summary>Identifies a committed domain event even when its physical offset can be reused.</summary>
/// <param name="Stream">The concrete source stream.</param>
/// <param name="Offset">The zero-based resource offset.</param>
/// <param name="EventId">The identity of the committed event at the offset.</param>
public sealed record DomainEventPosition(EventStreamAddress Stream, ulong Offset, Uuid EventId)
{
    /// <summary>Captures the identity and physical position of a committed record.</summary>
    public static DomainEventPosition FromRecord(DomainEventRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return new DomainEventPosition(record.Stream, record.ResourceOffset, record.Event.Metadata.EventId);
    }

    /// <summary>Checks whether the source still contains this event at its recorded position.</summary>
    public async ValueTask<bool> MatchesAsync(IDomainEventReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var record = await reader.ReadRecordAsync(Stream, Offset, ct).ConfigureAwait(false);
        return record is not null && record.Stream == Stream && record.ResourceOffset == Offset
            && record.Event.Metadata.EventId == EventId;
    }
}
