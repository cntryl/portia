namespace Cntryl.Portia;

/// <summary>Orders cursors issued by an event source for the same bound pattern.</summary>
/// <remarks>Opaque cursor text is not an ordering. Implementations must validate the cursor's
/// provider-defined binding, including its source pattern.</remarks>
public interface IDomainEventCursorComparer
{
    /// <summary>Compares two positions from the supplied pattern.</summary>
    /// <param name="pattern">The bound source pattern.</param>
    /// <param name="left">The first position.</param>
    /// <param name="right">The second position.</param>
    /// <returns>A negative, zero, or positive value when the first position is earlier, equal, or later.</returns>
    /// <exception cref="InvalidEventCursorException">A cursor fails the provider's binding validation.</exception>
    int Compare(EventStreamPattern pattern, EventCursor left, EventCursor right);
}
