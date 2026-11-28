namespace Cntryl.Portia;

/// <summary>
///     Describes a domain event read from a concrete stream, with its physical resource offset and the
///     pattern cursor used to continue the read.
/// </summary>
/// <param name="Stream">The concrete source stream.</param>
/// <param name="Event">The domain event.</param>
/// <param name="ResourceOffset">The zero-based physical offset within the concrete resource stream.</param>
/// <param name="NextCursor">
///     The opaque pattern position immediately after this record. Supply it unchanged with the same reader
///     and pattern to continue without reading this record again. It may differ from <paramref name="ResourceOffset" />.
/// </param>
public sealed record DomainEventRecord(
    EventStreamAddress Stream,
    DomainEvent Event,
    ulong ResourceOffset,
    EventCursor NextCursor);
