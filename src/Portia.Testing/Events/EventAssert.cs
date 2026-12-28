using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Cntryl.Portia.Testing;

/// <summary>Asserts committed stream contents and compares event payloads independently of Portia metadata.</summary>
public static class EventAssert
{
    static readonly ConditionalWeakTable<Type, PayloadMembers> Members = [];

    /// <summary>Expects an exact event type and, optionally, a matching payload or metadata.</summary>
    /// <typeparam name="TEvent">The expected concrete event type.</typeparam>
    /// <param name="predicate">An optional check that receives the event after its type matches.</param>
    /// <returns>An expectation for one record in a committed stream.</returns>
    public static EventExpectation Expect<TEvent>(Predicate<TEvent>? predicate = null) where TEvent : DomainEvent =>
        new(typeof(TEvent), predicate is null ? null : ev => predicate((TEvent)ev));

    /// <summary>Checks exactly the expected records, in physical offset order, for one committed stream.</summary>
    /// <param name="reader">The event reader for the application under test.</param>
    /// <param name="stream">The owning aggregate's stream.</param>
    /// <param name="expected">The events expected from offset zero, including any audits.</param>
    /// <param name="ct">Cancels the stream read.</param>
    /// <exception cref="ArgumentException">One of the expected entries is missing.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct" /> is canceled.</exception>
    /// <exception cref="InvalidOperationException">A record's stream, offset, type, payload, or the stream length differs.</exception>
    public static async ValueTask StreamAsync(
        IDomainEventReader reader,
        EventStreamAddress stream,
        IReadOnlyList<EventExpectation> expected,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(expected);
        ct.ThrowIfCancellationRequested();

        for (var index = 0; index < expected.Count; index++)
        {
            if (expected[index] is null)
                throw new ArgumentException($"The event expectation at offset {index} is missing.", nameof(expected));
        }

        var offset = 0;

        await foreach (var record in reader.ReadAsync(stream, ct).WithCancellation(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            if (record.Stream != stream)
                throw new InvalidOperationException($"Stream '{stream}' received a record from '{record.Stream}' at offset {offset}.");

            if (record.ResourceOffset != (ulong)offset)
                throw new InvalidOperationException($"Stream '{stream}' expected offset {offset}, found offset {record.ResourceOffset}.");

            var actualType = record.Event.GetType();

            if (offset == expected.Count)
                throw new InvalidOperationException($"Stream '{stream}' expected length {expected.Count}, found extra {actualType.Name} at offset {offset}.");

            var expectation = expected[offset];

            if (expectation.EventType != actualType)
                throw new InvalidOperationException($"Stream '{stream}' offset {offset}: expected {expectation.EventType.Name}, found {actualType.Name}.");

            if (expectation.Predicate is { } predicate && !predicate(record.Event))
                throw new InvalidOperationException($"Stream '{stream}' offset {offset}: {actualType.Name} did not match the predicate.");

            offset++;
        }

        ct.ThrowIfCancellationRequested();

        if (offset != expected.Count)
        {
            throw new InvalidOperationException(
                $"Stream '{stream}' expected length {expected.Count}, reached the end at offset {offset} while expecting {expected[offset].EventType.Name}.");
        }
    }

    /// <summary>Asserts that two events have the same type and business payload.</summary>
    /// <param name="expected">The expected event.</param>
    /// <param name="actual">The observed event.</param>
    /// <exception cref="InvalidOperationException">The payloads differ.</exception>
    [RequiresUnreferencedCode(
        "Structural event assertions require public payload fields and properties to be retained.")]
    public static void Equal(DomainEvent expected, DomainEvent actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        var difference = Difference(expected, actual, [with(PairComparer.Instance)]);

        if (difference is not null)
            throw new InvalidOperationException($"Event payload differs at {expected.GetType().Name}{difference}.");
    }

    /// <summary>Asserts that two event sequences have the same payloads in the same order.</summary>
    /// <param name="expected">The expected events.</param>
    /// <param name="actual">The observed events.</param>
    /// <exception cref="InvalidOperationException">The sequences or their payloads differ.</exception>
    [RequiresUnreferencedCode(
        "Structural event assertions require public payload fields and properties to be retained.")]
    public static void Equal(IReadOnlyList<DomainEvent> expected, IReadOnlyList<DomainEvent> actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        if (expected.Count != actual.Count)
        {
            throw new InvalidOperationException(
                $"Event count differs: expected {expected.Count}, actual {actual.Count}.");
        }

        for (var index = 0; index < expected.Count; index++)
        {
            var difference = Difference(expected[index], actual[index], [with(PairComparer.Instance)]);

            if (difference is not null)
                throw new InvalidOperationException($"Event payload differs at [{index}].{expected[index]?.GetType().Name}{difference}.");
        }
    }

    [RequiresUnreferencedCode(
        "Structural event assertions require public payload fields and properties to be retained.")]
    static string? Difference(object? expected, object? actual, HashSet<(object, object)> visited)
    {
        if (ReferenceEquals(expected, actual))
            return null;

        if (expected is null || actual is null || expected.GetType() != actual.GetType())
            return string.Empty;

        var type = expected.GetType();

        if (expected is string)
            return Equals(expected, actual) ? null : string.Empty;

        if (!type.IsValueType && !visited.Add((expected, actual)))
            return null;


        if (expected is IEnumerable expectedItems)
        {
            var left = Indexed(expectedItems);
            var right = Indexed((IEnumerable)actual);

            if (left.Count != right.Count)
                return ".Count";

            for (var index = 0; index < left.Count; index++)
            {
                var difference = Difference(left[index], right[index], visited);

                if (difference is not null)
                    return $"[{index}]{difference}";
            }

            return null;
        }

        if (type.IsPrimitive || type.IsEnum || type.Namespace == "System"
            || type.Namespace?.StartsWith("System.", StringComparison.Ordinal) == true)
        {
            return Equals(expected, actual) ? null : string.Empty;
        }

        var members = Members.GetValue(type, static payload => new PayloadMembers(payload));

        if (members.Properties.Length == 0 && members.Fields.Length == 0)
            return Equals(expected, actual) ? null : string.Empty;

        foreach (var property in members.Properties)
        {
            var difference = Difference(property.GetValue(expected), property.GetValue(actual), visited);

            if (difference is not null)
                return $".{property.Name}{difference}";
        }

        foreach (var field in members.Fields)
        {
            var difference = Difference(field.GetValue(expected), field.GetValue(actual), visited);

            if (difference is not null)
                return $".{field.Name}{difference}";
        }

        return null;
    }

    static IList Indexed(IEnumerable items) =>
        items is IList list && (items is not Array || items.GetType().IsSZArray)
            ? list
            : items.Cast<object?>().ToArray();

    sealed class PayloadMembers
    {
        [RequiresUnreferencedCode("Structural event assertions require public payload fields and properties to be retained.")]
        internal PayloadMembers(Type type)
        {
            Properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0
                    && property.DeclaringType != typeof(DomainEvent))
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .ToArray();
            Fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public)
                .OrderBy(field => field.Name, StringComparer.Ordinal).ToArray();
        }

        internal PropertyInfo[] Properties { get; }
        internal FieldInfo[] Fields { get; }
    }

    sealed class PairComparer : IEqualityComparer<(object, object)>
    {
        public static PairComparer Instance { get; } = new();

        public bool Equals((object, object) x, (object, object) y) =>
            ReferenceEquals(x.Item1, y.Item1) && ReferenceEquals(x.Item2, y.Item2);

        public int GetHashCode((object, object) pair) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(pair.Item1), RuntimeHelpers.GetHashCode(pair.Item2));
    }
}
