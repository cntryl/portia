using System.Buffers;
using System.Globalization;
using System.Text;

namespace Cntryl.Portia.Testing;

/// <summary>
///     Stores ordered aggregate event histories in memory for tests.
/// </summary>
/// <param name="timeProvider">Provides the observation time for stream progress.</param>
public sealed class InMemoryEventStore(TimeProvider timeProvider) : IEventStore, IDomainEventProgressReader, IProjectionRebuildSource
{
    readonly TimeProvider _clock = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    readonly Lock _gate = new();
    readonly string _instance = Guid.NewGuid().ToString("N");
    readonly Dictionary<EventStreamAddress, StreamHistory> _streams = [];
    readonly Dictionary<(string Realm, string Area), ArrayBufferWriter<DomainEventRecord>> _areas = [];
    readonly Dictionary<string, ArrayBufferWriter<DomainEventRecord>> _realms = [];

    /// <summary>Creates an in-memory event store using the system clock.</summary>
    public InMemoryEventStore() : this(TimeProvider.System)
    {
    }

    /// <inheritdoc />
    public IAsyncEnumerable<DomainEventRecord> ReadAsync(
        EventStreamAddress stream,
        ulong fromOffset,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(stream);
        ct.ThrowIfCancellationRequested();
        ReadOnlyMemory<DomainEventRecord> records;

        lock (_gate)
            records = _streams.GetValueOrDefault(stream)?.Records.WrittenMemory ?? default;

        if (fromOffset > (ulong)records.Length)
            throw new InvalidOperationException($"Offset '{fromOffset}' is beyond the end of aggregate stream '{stream}'.");

        return new HistoryRead(records, (int)fromOffset, null, ct);
    }

    /// <inheritdoc />
    public ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return ValueTask.FromResult(_streams.TryGetValue(stream, out var history) && offset < (ulong)history.Records.WrittenCount
                ? history.Records.WrittenSpan[(int)offset]
                : null);
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<DomainEventRecord> ReadAsync(
        EventStreamPattern pattern,
        EventCursor cursor,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (pattern.IsTenantTemplate)
            throw new ArgumentException("Bind the source pattern's tenant before reading events.", nameof(pattern));

        ct.ThrowIfCancellationRequested();
        var route = pattern.ToString();
        var fromOffset = Decode(cursor, route);
        ReadOnlyMemory<DomainEventRecord> records;

        lock (_gate)
            records = GetRecords(pattern)?.WrittenMemory ?? default;

        if (fromOffset > (ulong)records.Length)
            throw new InvalidEventCursorException();

        var binding = fromOffset < (ulong)records.Length && pattern.Scope != EventStreamPatternScope.Resource
            ? Binding(route)
            : null;
        return new HistoryRead(records, (int)fromOffset, binding, ct);
    }

    /// <inheritdoc />
    public int Compare(EventStreamPattern pattern, EventCursor left, EventCursor right)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (pattern.IsTenantTemplate)
            throw new ArgumentException("Bind the source pattern's tenant before comparing cursors.", nameof(pattern));

        return Decode(left, pattern.ToString()).CompareTo(Decode(right, pattern.ToString()));
    }

    /// <inheritdoc />
    public ValueTask<EventCursor> GetTailCursorAsync(
        EventStreamPattern pattern,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (pattern.IsTenantTemplate)
            throw new ArgumentException("Bind the source pattern's tenant before reading its tail.", nameof(pattern));

        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var head = (ulong)(GetRecords(pattern)?.WrittenCount ?? 0);
            return ValueTask.FromResult(head == 0 ? EventCursor.Start : Encode(pattern.ToString(), head));
        }
    }

    // Synthetic history is append-only, so its captured end remains available to replay.
    ValueTask<EventCursor> IProjectionRebuildSource.CaptureRebuildTargetAsync(EventStreamPattern pattern, CancellationToken ct) =>
        GetTailCursorAsync(pattern, ct);

    /// <inheritdoc />
    public ValueTask<EventStreamProgress> GetProgressAsync(
        EventStreamPattern pattern,
        EventCursor position,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (pattern.IsTenantTemplate)
        {
            throw new ArgumentException("Bind the processor's tenant before observing source progress.",
                nameof(pattern));
        }

        ct.ThrowIfCancellationRequested();
        var offset = Decode(position, pattern.ToString());
        lock (_gate)
        {
            var head = (ulong)(GetRecords(pattern)?.WrittenCount ?? 0);
            return ValueTask.FromResult(new EventStreamProgress(position, Encode(pattern.ToString(), head),
                offset <= head ? head - offset : null, offset <= head ? offset == head : null,
                _clock.GetUtcNow(), offset <= head ? head - offset : null));
        }
    }

    /// <inheritdoc />
    public ValueTask AppendAsync(
        EventStreamAddress stream,
        ulong expectedStreamPosition,
        IReadOnlyList<DomainEvent> events,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(events);
        ct.ThrowIfCancellationRequested();

        if (events.Count == 0)
        {
            return ValueTask.CompletedTask;
        }

        DomainEventValidation.ValidateBatch(events);
        lock (_gate)
        {
            var history = _streams.GetValueOrDefault(stream) ?? new StreamHistory();

            if ((ulong)history.Records.WrittenCount != expectedStreamPosition)
            {
                throw new EventStreamConcurrencyException(
                    $"Aggregate stream '{stream}' is at position '{history.Records.WrittenCount}', not expected position '{expectedStreamPosition}'.");
            }

            // ValidateBatch already checked metadata and uniqueness within this batch.
            for (var index = 0; index < events.Count; index++)
            {
                var eventId = events[index].Metadata.EventId;

                if (history.EventIds.Contains(eventId))
                    throw new InvalidOperationException($"Event ID '{eventId}' has already been appended.");
            }

            var areaKey = (stream.Realm, stream.Area);
            var area = _areas.GetValueOrDefault(areaKey) ?? new ArrayBufferWriter<DomainEventRecord>(4);
            var realm = _realms.GetValueOrDefault(stream.Realm) ?? new ArrayBufferWriter<DomainEventRecord>(4);

            // Only append beyond the published prefix. Previously captured memory keeps its
            // original length and array even if a later batch grows the writer.
            var streamBatch = history.Records.GetSpan(events.Count);
            var areaBatch = area.GetSpan(events.Count);
            var realmBatch = realm.GetSpan(events.Count);
            var binding = Binding(stream.ToString());
            _streams[stream] = history;
            _areas[areaKey] = area;
            _realms[stream.Realm] = realm;

            for (var index = 0; index < events.Count; index++)
            {
                var ev = events[index];
                var offset = (ulong)history.Records.WrittenCount + (ulong)index;
                var record = new DomainEventRecord(stream, ev, offset, Cursor(binding, offset + 1));
                _ = history.EventIds.Add(ev.Metadata.EventId);
                streamBatch[index] = record;
                areaBatch[index] = record;
                realmBatch[index] = record;
            }

            history.Records.Advance(events.Count);
            area.Advance(events.Count);
            realm.Advance(events.Count);
        }

        return ValueTask.CompletedTask;
    }

    internal static bool Matches(EventStreamAddress stream, EventStreamPattern pattern) =>
        (pattern.Realm is null || stream.Realm == pattern.Realm)
        && (pattern.Area is null || stream.Area == pattern.Area)
        && (pattern.Resource is null || stream.Resource == pattern.Resource);

    ArrayBufferWriter<DomainEventRecord>? GetRecords(EventStreamPattern pattern) => pattern.Scope switch
    {
        EventStreamPatternScope.Resource => _streams.GetValueOrDefault(
            new EventStreamAddress(pattern.Realm, pattern.Area!, pattern.Resource!))?.Records,
        EventStreamPatternScope.Area => _areas.GetValueOrDefault((pattern.Realm, pattern.Area!)),
        EventStreamPatternScope.Realm => _realms.GetValueOrDefault(pattern.Realm),
        _ => throw new ArgumentOutOfRangeException(nameof(pattern))
    };

    // Lets white-box tests name a position without depending on the token format.
    internal EventCursor CursorAt(EventStreamPattern pattern, ulong offset) => Encode(pattern.ToString(), offset);

    // Tokens bind this store instance and the pattern route, so another store's or pattern's
    // cursor is rejected instead of resuming at an unrelated offset.
    EventCursor Encode(string route, ulong offset) => Cursor(Binding(route), offset);

    static EventCursor Cursor(string binding, ulong offset) =>
        new($"mem:{binding}:{offset.ToString(CultureInfo.InvariantCulture)}");

    ulong Decode(EventCursor cursor, string route)
    {
        if (cursor == EventCursor.Start)
            return 0;

        var parts = cursor.Value!.Split(':');

        return parts.Length == 3 && parts[0] == "mem" && string.Equals(parts[1], Binding(route), StringComparison.Ordinal)
            && ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                ? offset
                : throw new InvalidEventCursorException();
    }

    string Binding(string route) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_instance + "\n" + route)).AsSpan(0, 8));

    sealed class StreamHistory
    {
        internal ArrayBufferWriter<DomainEventRecord> Records { get; } = new(4);
        internal HashSet<Uuid> EventIds { get; } = [];
    }

    sealed class HistoryRead(ReadOnlyMemory<DomainEventRecord> records, int offset, string? binding, CancellationToken readCt)
        : IAsyncEnumerable<DomainEventRecord>
    {
        public IAsyncEnumerator<DomainEventRecord> GetAsyncEnumerator(CancellationToken ct = default)
            => new HistoryEnumerator(records, offset, binding, readCt, ct);
    }

    sealed class HistoryEnumerator(
        ReadOnlyMemory<DomainEventRecord> records,
        int offset,
        string? binding,
        CancellationToken readCt,
        CancellationToken enumerationCt
    ) : IAsyncEnumerator<DomainEventRecord>
    {
        int _next = offset;

        public DomainEventRecord Current { get; private set; } = null!;

        public ValueTask<bool> MoveNextAsync()
        {
            readCt.ThrowIfCancellationRequested();
            enumerationCt.ThrowIfCancellationRequested();

            if (_next == records.Length)
                return ValueTask.FromResult(false);

            var record = records.Span[_next++];
            Current = binding is null ? record : record with { NextCursor = Cursor(binding, (ulong)_next) };
            return ValueTask.FromResult(true);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
