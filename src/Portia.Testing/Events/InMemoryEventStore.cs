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
    readonly Dictionary<(string Realm, string Area), ulong> _areaOffsets = [];
    readonly Lock _gate = new();
    readonly string _instance = Guid.NewGuid().ToString("N");
    readonly Dictionary<string, ulong> _realmOffsets = [];

    readonly Dictionary<(EventStreamAddress Stream, ulong ResourceOffset), (ulong Area, ulong Realm)>
        _scopeOffsets = [];

    readonly Dictionary<EventStreamAddress, HashSet<Uuid>> _eventIds = [];
    readonly Dictionary<EventStreamAddress, List<DomainEventRecord>> _streams = [];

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
        DomainEventRecord[] readBuffer;

        lock (_gate)
        {
            var records = _streams.TryGetValue(stream, out var committedRecords)
                ? committedRecords
                : [];

            readBuffer = fromOffset <= (ulong)records.Count
                ? [.. records.Skip((int)fromOffset)]
                : throw new InvalidOperationException(
                    $"Offset '{fromOffset}' is beyond the end of aggregate stream '{stream}'.");
        }

        return new BufferedAsyncEnumerable<DomainEventRecord>(readBuffer, ct);
    }

    /// <inheritdoc />
    public ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return ValueTask.FromResult(_streams.TryGetValue(stream, out var records) && offset < (ulong)records.Count
                ? records[(int)offset]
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
        DomainEventRecord[] readBuffer;

        lock (_gate)
        {
            var fromOffset = Decode(cursor, pattern.ToString());

            if (fromOffset > GetHead(pattern))
                throw new InvalidEventCursorException();

            readBuffer =
            [
                .. _streams
                    .Where(pair => Matches(pair.Key, pattern))
                    .SelectMany(pair => pair.Value)
                    .Where(record => GetPatternOffset(record, pattern) >= fromOffset)
                    .OrderBy(record => GetPatternOffset(record, pattern))
                    .Select(record => record with
                    {
                        NextCursor = Encode(pattern.ToString(), checked(GetPatternOffset(record, pattern) + 1))
                    })
            ];
        }

        return new BufferedAsyncEnumerable<DomainEventRecord>(readBuffer, ct);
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
            var head = GetHead(pattern);
            return ValueTask.FromResult(head == 0 ? EventCursor.Start : Encode(pattern.ToString(), head));
        }
    }

    // Synthetic history is append-only, so its captured end remains available to replay.
    ValueTask<EventCursor> IProjectionRebuildSource.CaptureRebuildTargetAsync(EventStreamPattern pattern, CancellationToken ct) =>
        GetTailCursorAsync(pattern, ct);

    async ValueTask<DomainEventPosition?> IProjectionRebuildSource.ReadRebuildTargetAsync(
        EventStreamPattern pattern,
        EventCursor target,
        CancellationToken ct
    )
    {
        if (target == EventCursor.Start)
            return null;

        var previous = Encode(pattern.ToString(), Decode(target, pattern.ToString()) - 1);
        await using var records = ReadAsync(pattern, previous, ct).GetAsyncEnumerator(ct);

        if (!await records.MoveNextAsync().ConfigureAwait(false) || records.Current.NextCursor != target)
            throw new InvalidEventCursorException();

        return DomainEventPosition.FromRecord(records.Current);
    }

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
            var head = GetHead(pattern);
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
            if (!_streams.TryGetValue(stream, out var committedRecords))
            {
                committedRecords = [];
            }

            if ((ulong)committedRecords.Count != expectedStreamPosition)
            {
                throw new EventStreamConcurrencyException(
                    $"Aggregate stream '{stream}' is at position '{committedRecords.Count}', not expected position '{expectedStreamPosition}'.");
            }

            _eventIds.TryGetValue(stream, out var committedIds);
            var batchIds = new HashSet<Uuid>(events.Count);

            for (var index = 0; index < events.Count; index++)
            {
                var ev = events[index];
                DomainEventValidation.Validate(ev);
                var eventId = ev.Metadata.EventId;

                if ((committedIds?.Contains(eventId) ?? false) || !batchIds.Add(eventId))
                {
                    throw new InvalidOperationException($"Event ID '{eventId}' has already been appended.");
                }
            }

            var areaKey = (stream.Realm, stream.Area);
            var areaOffset = _areaOffsets.GetValueOrDefault(areaKey);
            var realmOffset = _realmOffsets.GetValueOrDefault(stream.Realm);

            // Finish validation and checked arithmetic before making any part of the batch visible.
            _ = checked(expectedStreamPosition + (ulong)events.Count);
            var finalAreaOffset = checked(areaOffset + (ulong)events.Count);
            var finalRealmOffset = checked(realmOffset + (ulong)events.Count);
            _streams[stream] = committedRecords;

            if (committedIds is null)
            {
                _eventIds[stream] = committedIds = [with(batchIds.Count)];
            }

            committedIds.UnionWith(batchIds);

            for (var index = 0; index < events.Count; index++)
            {
                var resourceOffset = checked(expectedStreamPosition + (ulong)index);
                var eventAreaOffset = checked(areaOffset + (ulong)index);
                var eventRealmOffset = checked(realmOffset + (ulong)index);
                _scopeOffsets.Add((stream, resourceOffset), (eventAreaOffset, eventRealmOffset));
                committedRecords.Add(new DomainEventRecord(
                    stream,
                    events[index],
                    resourceOffset,
                    Encode(stream.ToString(), checked(resourceOffset + 1))));
            }

            _areaOffsets[areaKey] = finalAreaOffset;
            _realmOffsets[stream.Realm] = finalRealmOffset;
        }

        return ValueTask.CompletedTask;
    }

    internal static bool Matches(EventStreamAddress stream, EventStreamPattern pattern) =>
        (pattern.Realm is null || stream.Realm == pattern.Realm)
        && (pattern.Area is null || stream.Area == pattern.Area)
        && (pattern.Resource is null || stream.Resource == pattern.Resource);

    ulong GetPatternOffset(DomainEventRecord record, EventStreamPattern pattern) => pattern.Scope switch
    {
        EventStreamPatternScope.Resource => record.ResourceOffset,
        EventStreamPatternScope.Area => _scopeOffsets[(record.Stream, record.ResourceOffset)].Area,
        EventStreamPatternScope.Realm => _scopeOffsets[(record.Stream, record.ResourceOffset)].Realm,
        _ => throw new ArgumentOutOfRangeException(nameof(pattern))
    };

    ulong GetHead(EventStreamPattern pattern) => pattern.Scope switch
    {
        EventStreamPatternScope.Resource => (ulong)(_streams.GetValueOrDefault(
            new EventStreamAddress(pattern.Realm, pattern.Area!, pattern.Resource!))?.Count ?? 0),
        EventStreamPatternScope.Area => _areaOffsets.GetValueOrDefault((pattern.Realm, pattern.Area!)),
        EventStreamPatternScope.Realm => _realmOffsets.GetValueOrDefault(pattern.Realm),
        _ => throw new ArgumentOutOfRangeException(nameof(pattern))
    };

    // Lets white-box tests name a position without depending on the token format.
    internal EventCursor CursorAt(EventStreamPattern pattern, ulong offset) => Encode(pattern.ToString(), offset);

    // Tokens bind this store instance and the pattern route, so another store's or pattern's
    // cursor is rejected instead of resuming at an unrelated offset.
    EventCursor Encode(string route, ulong offset) =>
        new($"mem:{Binding(route)}:{offset.ToString(CultureInfo.InvariantCulture)}");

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

    sealed class BufferedAsyncEnumerable<T>(T[] items, CancellationToken readCt)
        : IAsyncEnumerable<T>
    {
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken ct = default)
            => new BufferedAsyncEnumerator<T>(items, readCt, ct);
    }

    sealed class BufferedAsyncEnumerator<T> : IAsyncEnumerator<T>
    {
        readonly CancellationToken _ct;
        readonly T[] _items;
        readonly CancellationTokenSource? _linkedCts;
        int _index = -1;

        public BufferedAsyncEnumerator(
            T[] items,
            CancellationToken readCt,
            CancellationToken enumerationCt
        )
        {
            _items = items;
            _linkedCts = readCt.CanBeCanceled && enumerationCt.CanBeCanceled && readCt != enumerationCt
                ? CancellationTokenSource.CreateLinkedTokenSource(readCt, enumerationCt)
                : null;
            _ct = _linkedCts?.Token ?? (readCt.CanBeCanceled ? readCt : enumerationCt);
        }

        public T Current => _items[_index];

        public ValueTask<bool> MoveNextAsync()
        {
            _ct.ThrowIfCancellationRequested();
            _index++;
            return ValueTask.FromResult(_index < _items.Length);
        }

        public ValueTask DisposeAsync()
        {
            _linkedCts?.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
