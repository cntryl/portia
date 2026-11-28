namespace Cntryl.Portia;

/// <summary>
///     Indicates that a reader cannot interpret an event cursor supplied for a pattern read.
/// </summary>
/// <remarks>
///     The cursor is opaque. This exception does not guarantee that a reader detects a well-formed
///     cursor issued by another reader or for another pattern.
/// </remarks>
public sealed class InvalidEventCursorException : ArgumentException
{
    /// <summary>Creates the exception used when a reader cannot interpret a cursor.</summary>
    public InvalidEventCursorException()
        : base("The event cursor cannot be interpreted by this reader.", "cursor")
    {
    }
}
