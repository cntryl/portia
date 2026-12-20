namespace Cntryl.Portia.Testing;

/// <summary>The expected event at one position in a stream assertion. Create it with <see cref="EventAssert.Expect{TEvent}" />.</summary>
public sealed class EventExpectation
{
    internal EventExpectation(Type eventType, Predicate<DomainEvent>? predicate)
    {
        EventType = eventType;
        Predicate = predicate;
    }

    internal Type EventType { get; }
    internal Predicate<DomainEvent>? Predicate { get; }
}
