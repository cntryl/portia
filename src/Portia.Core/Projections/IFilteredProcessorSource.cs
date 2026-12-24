namespace Cntryl.Portia;

// A filtered page accounts for every scanned position, including records excluded on the wire.
interface IFilteredProcessorSource
{
    ValueTask<FilteredProcessorPage?> ReadProcessorPageAsync(
        EventStreamPattern pattern,
        EventCursor cursor,
        IReadOnlyList<Type> eventTypes,
        int limit,
        CancellationToken ct
    );
}

// Retain the checkpoint evidence and lag timestamp without retaining the event payload.
readonly record struct ProcessorSource(DomainEventPosition Position, DateTimeOffset OccurredOn)
{
    internal ProcessorSource(DomainEventRecord record)
        : this(DomainEventPosition.FromRecord(record), record.Event.Metadata.OccurredOn)
    {
    }
}

sealed record FilteredProcessorPage(
    IReadOnlyList<DomainEventRecord> Events,
    EventCursor NextCursor,
    ProcessorSource? Source,
    int Scanned,
    bool CaughtUp,
    // Indices into Events where a new contiguous run starts after a filtered range.
    IReadOnlyList<int>? GroupStarts = null
);
