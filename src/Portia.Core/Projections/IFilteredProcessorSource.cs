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

sealed record FilteredProcessorPage(
    IReadOnlyList<DomainEventRecord> Events,
    EventCursor NextCursor,
    DomainEventPosition? Source,
    int Scanned,
    bool CaughtUp
);
