namespace Cntryl.Portia;

// Providers can report the encoded size without allocating or serializing the materialized event again.
interface IProcessorReplaySource
{
    IAsyncEnumerable<ProcessorReplayRecord> ReadReplayAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct);
}

readonly record struct ProcessorReplayRecord(DomainEventRecord Record, int PayloadBytes);
