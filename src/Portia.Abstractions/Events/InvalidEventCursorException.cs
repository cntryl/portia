namespace Cntryl.Portia;

/// <summary>
///     Indicates that a reader cannot interpret an event cursor supplied for a pattern read.
/// </summary>
/// <remarks>
///     Raised for a cursor that is malformed, issued by another kind of reader or for another pattern, or
///     positioned outside the source's retained history. The caller supplied a cursor the source cannot
///     resume; resynchronize, for example from <see cref="IDomainEventReader.GetTailCursorAsync" />. Source,
///     data-integrity, and provider failures use other exception types.
/// </remarks>
public sealed class InvalidEventCursorException : ArgumentException
{
    /// <summary>Creates the exception used when a reader cannot interpret a cursor.</summary>
    public InvalidEventCursorException()
        : base("The event cursor cannot be interpreted by this reader.", "cursor")
    {
    }
}
