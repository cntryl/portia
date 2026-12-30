using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Persists aggregate event histories in Fitz streams.
/// </summary>
public sealed class FitzEventStore : IEventStore, IDomainEventNotifier, IDomainEventProgressReader, IDomainEventCursorComparer,
    IProjectionRebuildSource, IFilteredProcessorSource, IRecentStreamSource, IProcessorReplaySource
{
    const int StreamFilterUnsupportedVersion = 2055;
    const ulong ReadPageSize = 1024;
    // Fitz can prefetch one additional page. The broker includes a larger record alone if it fits one frame.
    const ulong ReadByteBudget = 256 * 1024;
    readonly Func<IStreamClient> _appends;
    readonly TimeProvider _clock;
    readonly ILogger<FitzEventStore>? _logger;
    readonly IDomainEventSerializer _serializer;
    readonly IStreamClient _streams;
    readonly FitzEventWakeups _wakeups;
    readonly ConditionalWeakTable<IReadOnlyList<Type>, ProcessorFilter> _processorFilters = [];
    readonly ConcurrentDictionary<(string Name, int Version), StreamFilterClause> _exclusions = [];

    // Realm and area positions this store has seen inside the source, per pattern route. Older brokers
    // expose no realm or area head, so an empty read cannot tell a caught-up cursor from one beyond the
    // source without a probe. A position at or below one already seen needs no probe. The source never
    // moves a seen position beyond its head; losing broker data underneath a running process is not
    // detected here.
    readonly FitzVerifiedPositionCache _verifiedPositions = new();

    /// <summary>
    ///     Creates a Fitz-backed event store.
    /// </summary>
    /// <param name="streams">The Fitz stream client.</param>
    /// <param name="serializer">The durable domain-event serializer.</param>
    public FitzEventStore(IStreamClient streams, IDomainEventSerializer serializer)
        : this(streams, serializer, null)
    {
    }

    /// <summary>
    ///     Creates a Fitz-backed event store with an optional logger for nonfatal session cleanup faults.
    /// </summary>
    /// <param name="streams">The Fitz stream client.</param>
    /// <param name="serializer">The durable domain-event serializer.</param>
    /// <param name="logger">Reports cleanup failures after a confirmed commit.</param>
    public FitzEventStore(
        IStreamClient streams,
        IDomainEventSerializer serializer,
        ILogger<FitzEventStore>? logger
    ) : this(streams, serializer, logger, TimeProvider.System)
    {
    }

    /// <summary>Creates a Fitz-backed event store with an application clock for progress observations.</summary>
    /// <param name="streams">The Fitz stream client.</param>
    /// <param name="serializer">The durable domain-event serializer.</param>
    /// <param name="logger">Reports cleanup failures after a confirmed commit.</param>
    /// <param name="timeProvider">Provides the observation time for stream progress.</param>
    public FitzEventStore(
        IStreamClient streams,
        IDomainEventSerializer serializer,
        ILogger<FitzEventStore>? logger,
        TimeProvider timeProvider
    ) : this(streams, serializer, logger, timeProvider, null)
    {
    }

    // Appends can use a connection of their own. Everything else stays on the first one.
    internal FitzEventStore(
        IStreamClient streams,
        IDomainEventSerializer serializer,
        ILogger<FitzEventStore>? logger,
        TimeProvider timeProvider,
        Func<IStreamClient>? appends
    )
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(serializer);

        _streams = streams;
        _appends = appends ?? (() => streams);
        _serializer = serializer;
        _logger = logger;
        _clock = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _wakeups = new FitzEventWakeups(streams, _clock);
    }

    internal StreamFilterSet? CreateProcessorFilter(IReadOnlyList<Type> eventTypes)
    {
        if (_serializer is not JsonDomainEventSerializer serializer || eventTypes.Count == 0)
            return null;

        // Generated dispatch shares the same type list across passes. Keep a snapshot so a
        // changed selection or a new catalog entry cannot reuse an obsolete exclusion.
        var catalogSize = serializer.CatalogSize;

        if (_processorFilters.TryGetValue(eventTypes, out var cached) && cached.Matches(eventTypes, catalogSize))
            return cached.Filter;

        // Exclude only exact schema versions with a known incompatible CLR type. Untagged records
        // and versions absent from this catalog still take the ordinary deserialization path.
        var clauses = serializer.DescribeExcludedEvents(eventTypes)
            .Select(discriminator => _exclusions.GetOrAdd(discriminator, static excluded => new StreamFilterClause
            {
                Kind = StreamFilterClauseKind.NotEquals,
                Value = EncodeDiscriminator(excluded)
            }))
            .ToArray();
        var filter = clauses.Length == 0 ? null : new StreamFilterSet { Clauses = Array.AsReadOnly(clauses) };
        _processorFilters.AddOrUpdate(eventTypes, new ProcessorFilter(eventTypes.ToArray(), catalogSize, filter));
        return filter;
    }

    sealed record ProcessorFilter(Type[] Types, int CatalogSize, StreamFilterSet? Filter)
    {
        internal bool Matches(IReadOnlyList<Type> types, int catalogSize)
        {
            if (CatalogSize != catalogSize || Types.Length != types.Count)
                return false;

            for (var index = 0; index < Types.Length; index++)
            {
                if (Types[index] != types[index])
                    return false;
            }

            return true;
        }
    }

    ValueTask<FilteredProcessorPage?> IFilteredProcessorSource.ReadProcessorPageAsync(
        EventStreamPattern pattern,
        EventCursor cursor,
        IReadOnlyList<Type> eventTypes,
        int limit,
        CancellationToken ct
    ) => ReadProcessorPageAsync(pattern, cursor, eventTypes, limit, ct);

    internal async ValueTask<FilteredProcessorPage?> ReadProcessorPageAsync(
        EventStreamPattern pattern,
        EventCursor cursor,
        IReadOnlyList<Type> eventTypes,
        int limit,
        CancellationToken ct
    )
    {
        // The initial optimization only handles bound area and realm reads.
        if (pattern.IsTenantTemplate || pattern.Scope == EventStreamPatternScope.Resource ||
            CreateProcessorFilter(eventTypes) is not { } filter)
        {
            return null;
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var route = pattern.ToString();
        var binding = FitzEventCursor.Bind(route);
        var offset = binding.Decode(cursor);
        var next = offset;
        StreamReadBatch page;

        try
        {
            page = await ReadBatchAsync(route, offset, (ulong)limit, filter: filter, ct: ct).ConfigureAwait(false);
        }
        catch (StreamException ex) when (ex.DomainCode == StreamFilterUnsupportedVersion)
        {
            return null;
        }

        var events = new List<DomainEventRecord>();
        List<int>? groupStarts = null;
        DomainEventRecord? lastRecord = null;
        string? filteredTailRoute = null;

        foreach (var item in page.Items)
        {
            if (item.Kind == StreamReadItemKind.Event)
            {
                var record = MapPatternRecord(item, pattern, offset, next, binding);

                if (filteredTailRoute is not null && events.Count != 0)
                    (groupStarts ??= []).Add(events.Count);

                events.Add(record);
                lastRecord = record;
                filteredTailRoute = null;
                next = checked(next + 1);
                continue;
            }

            var (first, last) = item.Kind switch
            {
                StreamReadItemKind.Filtered => (item.Offset, item.Offset),
                StreamReadItemKind.FilteredRange => (item.FromOffset, item.ToOffset),
                _ => throw new InvalidEventCursorException()
            };

            if (item is not { Reason: StreamFilteredReason.ServerFilter, Record: null } ||
                !FitzEventStreamPatternOffsets.Matches(EventStreamAddress.Parse(item.Route), pattern) ||
                first != next || last < first || last - offset >= (ulong)limit)
            {
                throw new InvalidEventCursorException();
            }

            filteredTailRoute = item.Route;
            next = checked(last + 1);
        }

        if (next - offset > (ulong)limit || page.FromOffset != offset || page.NextOffset != next ||
            (next == offset && !page.CaughtUp))
        {
            throw new InvalidEventCursorException();
        }

        if (filteredTailRoute is not null)
        {
            // Filter markers describe physical positions, not event identities. Anchor a trailing
            // filtered range to the concrete record before offering a checkpoint for it.
            var previous = next - 1;
            var proof = await ReadBatchAsync(route, previous, 1, ct: ct).ConfigureAwait(false);

            if (proof.Items is not [{ Kind: StreamReadItemKind.Event } item] || item.Route != filteredTailRoute)
                throw new InvalidEventCursorException();

            var record = MapPatternRecord(item, pattern, previous, previous, binding);

            if (eventTypes.Any(type => type.IsInstanceOfType(record.Event)))
                throw new InvalidEventCursorException();

            lastRecord = record;
        }

        if (next > offset)
        {
            VerifyPosition(route, next);
        }
        else if (offset > 0 && !IsVerifiedPosition(route, offset))
        {
            var progress = await GetProgressAsync(pattern, cursor, ct).ConfigureAwait(false);

            if ((progress.SourcePosition is null && progress.IsCaughtUp is null) ||
                (progress.SourcePosition is { } position && binding.Decode(position) < offset))
            {
                throw new InvalidEventCursorException();
            }

            VerifyPosition(route, offset);
        }

        return new FilteredProcessorPage(events, next == offset ? cursor : binding.Encode(next),
            lastRecord is null ? null : new ProcessorSource(lastRecord),
            (int)(next - offset), page.CaughtUp, groupStarts);
    }

    static string EncodeDiscriminator((string Name, int Version) discriminator) =>
        string.Create(CultureInfo.InvariantCulture, $"{discriminator.Version}:{discriminator.Name}");

    internal IDisposable WatchConnection(Func<ConnectionState> state, TimeSpan? interval = null) =>
        _wakeups.WatchConnection(state, interval);

    /// <inheritdoc />
    public ValueTask<IDomainEventSubscription> SubscribeAsync(
        EventStreamPattern pattern,
        CancellationToken ct = default
    ) => _wakeups.SubscribeAsync(pattern, ct);

    /// <inheritdoc />
    public IAsyncEnumerable<DomainEventRecord> ReadAsync(
        EventStreamAddress stream,
        ulong fromOffset,
        CancellationToken ct
    ) =>
        ReadPagesAsync(
            stream,
            nameof(stream),
            "stream",
            () => (stream.ToString(), fromOffset, null),
            (item, nextOffset, binding) => MapResourceRecord(stream, item.Record ?? throw new InvalidOperationException(
                $"A Fitz stream in area '{stream.Area}' contains a gap at offset '{item.Offset}'."), nextOffset, binding),
            ct);

    /// <inheritdoc />
    public async ValueTask<DomainEventRecord?> ReadRecordAsync(
        EventStreamAddress stream,
        ulong offset,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(stream);
        ct.ThrowIfCancellationRequested();
        var route = stream.ToString();
        var page = await ReadBatchAsync(route, offset, 1, ct: ct).ConfigureAwait(false);

        if (page.Items is not [{ Record: { } record }] || record.Offset != offset)
            return null;

        if (!string.Equals(record.Route, route, StringComparison.Ordinal))
            throw new InvalidOperationException("Fitz returned a record from a different resource stream.");

        return MapResourceRecord(stream, record, offset, FitzEventCursor.Bind(route));
    }

    DomainEventRecord MapResourceRecord(EventStreamAddress stream, StreamRecord record, ulong expectedOffset, FitzEventCursor.Binding binding)
    {
        if (record.Offset != expectedOffset)
        {
            throw new InvalidOperationException(
                $"Fitz stream offset '{record.Offset}' does not match expected offset '{expectedOffset}'.");
        }

        var ev = _serializer.Deserialize(record.Body);
        DomainEventValidation.Validate(ev);
        return new DomainEventRecord(stream, ev, record.Offset, binding.Encode(checked(record.Offset + 1)));
    }

    /// <inheritdoc />
    public IAsyncEnumerable<DomainEventRecord> ReadAsync(
        EventStreamPattern pattern,
        EventCursor cursor,
        CancellationToken ct
    ) => ReadPatternAsync(pattern, cursor, static (record, _) => record, ct);

    IAsyncEnumerable<ProcessorReplayRecord> IProcessorReplaySource.ReadReplayAsync(
        EventStreamPattern pattern,
        EventCursor cursor,
        CancellationToken ct
    ) => ReadPatternAsync(pattern, cursor, static (record, bytes) => new ProcessorReplayRecord(record, bytes), ct);

    IAsyncEnumerable<T> ReadPatternAsync<T>(
        EventStreamPattern pattern,
        EventCursor cursor,
        Func<DomainEventRecord, int, T> select,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (pattern.IsTenantTemplate)
            throw new ArgumentException("Bind the source pattern's tenant before reading events.", nameof(pattern));

        var route = pattern.ToString();
        FitzEventCursor.Binding? bound = cursor == EventCursor.Start ? null : FitzEventCursor.Bind(route);
        var offset = bound?.Decode(cursor) ?? 0;

        return ReadPagesAsync(
            pattern,
            nameof(pattern),
            "pattern",
            () => (route, offset, bound),
            (item, nextOffset, binding) => select(MapPatternRecord(item, pattern, offset, nextOffset, binding), item.Record!.Body.Length),
            ct);
    }

    DomainEventRecord MapPatternRecord(
        StreamReadItem item,
        EventStreamPattern pattern,
        ulong offset,
        ulong nextOffset,
        FitzEventCursor.Binding binding
    )
    {
        var record = item.Record ?? throw new InvalidOperationException(
            $"A Fitz stream pattern read contains a gap at offset '{item.Offset}'.");
        var metadata = record.Metadata ?? throw new InvalidOperationException(
            "A Portia Fitz record does not contain its concrete stream route.");
        var stream = EventStreamAddress.Parse(Encoding.UTF8.GetString(metadata.Span));

        if (item.Route != record.Route || stream != EventStreamAddress.Parse(record.Route))
        {
            throw new InvalidOperationException(
                $"The metadata stream of the record at offset '{record.Offset}' does not match its Fitz route.");
        }

        if (!FitzEventStreamPatternOffsets.Matches(stream, pattern))
        {
            throw new InvalidOperationException(
                $"A stream in area '{stream.Area}' does not match the pattern it was read through.");
        }

        var areaOffset = record.AreaOffset;
        var realmOffset = record.RealmOffset;
        var scopeOffset = FitzEventStreamPatternOffsets.GetPatternOffset(
            pattern, record.Offset, areaOffset, realmOffset);

        // Expiry skips offsets without markers; a first record past the requested position means
        // the cursor's position is no longer retained, while a later skip is a history gap.
        if (scopeOffset > nextOffset && nextOffset == offset)
            throw new InvalidEventCursorException();

        if (scopeOffset != nextOffset)
        {
            throw new InvalidOperationException(
                $"Fitz pattern offset '{scopeOffset}' does not match expected offset '{nextOffset}'.");
        }

        var ev = _serializer.Deserialize(record.Body);
        DomainEventValidation.Validate(ev);
        return new DomainEventRecord(stream, ev, record.Offset, binding.Encode(checked(scopeOffset + 1)));
    }

    /// <inheritdoc />
    public int Compare(EventStreamPattern pattern, EventCursor left, EventCursor right)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (pattern.IsTenantTemplate)
            throw new ArgumentException("Bind the source pattern's tenant before comparing cursors.", nameof(pattern));

        if (left == EventCursor.Start && right == EventCursor.Start)
            return 0;

        var binding = FitzEventCursor.Bind(pattern.ToString());
        return binding.Decode(left).CompareTo(binding.Decode(right));
    }

    async ValueTask<EventCursor> IProjectionRebuildSource.CaptureRebuildTargetAsync(
        EventStreamPattern pattern,
        CancellationToken ct
    )
    {
        if (pattern.IsTenantTemplate || pattern.Scope == EventStreamPatternScope.Resource)
            throw new NotSupportedException("Versioned projection replay requires a bound Fitz realm or area pattern.");

        var metadata = await _streams.MetadataAsync(pattern.ToString(), ct).ConfigureAwait(false);

        // The native counter includes expired positions. A fallback tail can make a lost history look empty.
        if (!TryGetPatternHead(metadata, pattern, out var head))
            throw new NotSupportedException("Versioned projection replay requires Fitz pattern metadata.");

        return head == 0 ? EventCursor.Start : Cursor(pattern, head);
    }

    /// <inheritdoc />
    public async ValueTask<EventCursor> GetTailCursorAsync(
        EventStreamPattern pattern,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (pattern.IsTenantTemplate)
            throw new ArgumentException("Bind the source pattern's tenant before reading its tail.", nameof(pattern));

        ct.ThrowIfCancellationRequested();

        if (pattern.Scope == EventStreamPatternScope.Resource)
        {
            var metadata = await _streams.MetadataAsync(pattern.ToString(), ct).ConfigureAwait(false);
            var head = metadata.RecordCount == 0 ? 0 : checked(metadata.LastOffset + 1);
            return head == 0 ? EventCursor.Start : Cursor(pattern, head);
        }

        var patternMetadata = await _streams.MetadataAsync(pattern.ToString(), ct).ConfigureAwait(false);

        if (TryGetPatternHead(patternMetadata, pattern, out var patternHead))
            return patternHead == 0 ? EventCursor.Start : Cursor(pattern, patternHead);

        // Older brokers do not expose pattern metadata. Walk bounded pages without deserializing
        // event bodies until the source reports its current end.
        var offset = 0UL;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await ReadBatchAsync(pattern.ToString(), offset, ReadPageSize, ct: ct).ConfigureAwait(false);

            if (page.NextOffset < offset)
                throw new InvalidOperationException("Fitz returned a tail cursor behind the requested position.");

            if (page.CaughtUp)
                return page.NextOffset == 0 ? EventCursor.Start : Cursor(pattern, page.NextOffset);

            if (page.NextOffset == offset)
                throw new InvalidOperationException("Fitz did not advance while locating the source tail.");

            offset = page.NextOffset;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Samples at most 1,024 source entries plus one preceding-position probe without deserializing events.
    ///     Diagnostic reads request a 256 KiB provider byte budget. Broker metadata supplies a source
    ///     position when supported; older brokers fall back to the bounded read's durable position.
    ///     Larger backlogs report a proven lower bound rather than an estimated exact count.
    /// </remarks>
    public async ValueTask<EventStreamProgress> GetProgressAsync(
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
        var offset = FitzEventCursor.Decode(position, pattern.ToString());

        if (pattern.Scope == EventStreamPatternScope.Resource)
        {
            var metadata = await _streams.MetadataAsync(pattern.ToString(), ct).ConfigureAwait(false);
            var head = metadata.RecordCount == 0 ? 0 : checked(metadata.LastOffset + 1);
            var readable = offset <= head && (metadata.RecordCount == 0 || offset >= metadata.FirstOffset);
            ulong? pending = readable && offset == head ? 0 : null;
            var lowerBound = pending;

            if (readable && head > offset)
            {
                // Metadata gives the source position, but cannot establish whether retention has
                // withheld an event inside those bounds. Verify a bounded range before counting it.
                var resourcePage = await ReadBatchAsync(pattern.ToString(), offset,
                        Math.Min(head - offset, ReadPageSize), ct: ct)
                    .ConfigureAwait(false);
                var observed = InspectProgressRecords(pattern, offset, resourcePage.Items, exclusiveHead: head);
                lowerBound = observed.Count;

                if (observed.Contiguous && observed.Count == head - offset)
                    pending = observed.Count;
            }


            return new EventStreamProgress(position, Cursor(pattern, head), pending,
                offset <= head ? offset == head : null, _clock.GetUtcNow(), lowerBound);
        }

        var patternMetadata = await _streams.MetadataAsync(pattern.ToString(), ct).ConfigureAwait(false);

        if (TryGetPatternHead(patternMetadata, pattern, out var patternHead))
        {
            if (offset > patternHead)
            {
                return new EventStreamProgress(position, Cursor(pattern, patternHead), null, null,
                    _clock.GetUtcNow());
            }

            if (offset == patternHead)
            {
                return new EventStreamProgress(position, Cursor(pattern, patternHead), 0, true,
                    _clock.GetUtcNow(), 0);
            }

            var patternPage = await ReadBatchAsync(pattern.ToString(), offset,
                    Math.Min(patternHead - offset, ReadPageSize), ct: ct)
                .ConfigureAwait(false);
            var patternRecords = InspectProgressRecords(pattern, offset, patternPage.Items,
                exclusiveHead: patternHead);
            var pending = patternRecords.Contiguous && patternRecords.Count == patternHead - offset
                ? patternRecords.Count
                : (ulong?)null;
            return new EventStreamProgress(position, Cursor(pattern, patternHead), pending, false,
                _clock.GetUtcNow(), patternRecords.Count);
        }

        // Older brokers do not expose pattern metadata. Inspect one bounded page without
        // deserializing application payloads.
        var legacyPage = await ReadBatchAsync(pattern.ToString(), offset, ReadPageSize, ct: ct)
            .ConfigureAwait(false);
        var records = InspectProgressRecords(pattern, offset, legacyPage.Items);

        if (!legacyPage.CaughtUp)
        {
            return new EventStreamProgress(position, null, null, legacyPage.Items.Count == 0 ? null : false,
                _clock.GetUtcNow(), records.Count);
        }

        if (legacyPage.Items.Count == 0)
        {
            return await ObserveEmptyPatternAsync(pattern, position, offset, legacyPage.NextOffset, ct)
                .ConfigureAwait(false);
        }

        var sourcePosition = legacyPage.NextOffset;

        if (sourcePosition < records.NextOffset)
            throw new InvalidOperationException("Fitz returned a source cursor behind its records.");

        ulong? pendingEvents = records.Contiguous && sourcePosition == records.NextOffset ? records.Count : null;
        return new EventStreamProgress(position, Cursor(pattern, sourcePosition), pendingEvents, false,
            _clock.GetUtcNow(), records.Count);
    }

    async ValueTask<RecentStreams> IRecentStreamSource.ReadRecentStreamsAsync(
        string realm,
        ulong after,
        int limit,
        CancellationToken ct
    )
    {
        var pattern = EventStreamPattern.ForPattern(realm);
        var route = pattern.ToString();
        var metadata = await _streams.MetadataAsync(route, ct).ConfigureAwait(false);

        // Finding the end of an older broker's realm means reading all of it, which costs more than it saves.
        if (!TryGetPatternHead(metadata, pattern, out var head) || head <= after)
            return new RecentStreams([], after);

        var offset = Math.Max(after, head - Math.Min(head, (ulong)limit));
        var streams = new List<RecentStream>();

        while (offset < head)
        {
            var page = await ReadBatchAsync(route, offset, head - offset, ct: ct)
                .ConfigureAwait(false);

            foreach (var record in page.Records)
                streams.Add(new RecentStream(EventStreamAddress.Parse(record.Route), record.Timestamp));

            if (page.NextOffset <= offset)
                break;

            offset = page.NextOffset;
        }

        streams.Reverse();
        return new RecentStreams(streams, head);
    }

    async ValueTask<EventStreamProgress> ObserveEmptyPatternAsync(
        EventStreamPattern pattern,
        EventCursor position,
        ulong offset,
        ulong nextOffset,
        CancellationToken ct
    )
    {
        if (nextOffset > offset)
        {
            return new EventStreamProgress(position, Cursor(pattern, nextOffset), null, false,
                _clock.GetUtcNow(), 0);
        }

        if (offset == 0)
            return new EventStreamProgress(position, null, 0, true, _clock.GetUtcNow(), 0);

        // Empty reads initialize their cursor from the requested offset. Verify one preceding
        // position before calling a nonzero checkpoint caught up: the checkpoint may be ahead
        // of a restored or replaced source. This adds at most one source entry to the probe.
        var preceding = await ReadBatchAsync(pattern.ToString(), offset - 1, 1, ct: ct).ConfigureAwait(false);
        var observed = InspectProgressRecords(pattern, offset - 1, preceding.Items, countFrom: offset);

        if (!preceding.CaughtUp)
        {
            return new EventStreamProgress(position, null, null, observed.Count > 0 ? false : null,
                _clock.GetUtcNow(), observed.Count);
        }

        var head = preceding.NextOffset;

        if (preceding.Items.Count == 0 && head <= offset - 1)
            return new EventStreamProgress(position, null, null, null, _clock.GetUtcNow());


        if (head < observed.NextOffset)
            throw new InvalidOperationException("Fitz returned a source cursor behind its records.");

        if (head == offset)
            return new EventStreamProgress(position, Cursor(pattern, head), 0, true, _clock.GetUtcNow(), 0);

        return new EventStreamProgress(position, Cursor(pattern, head), null, false, _clock.GetUtcNow(), observed.Count);
    }

    static (ulong Count, bool Contiguous, ulong NextOffset) InspectProgressRecords(
        EventStreamPattern pattern,
        ulong offset,
        IReadOnlyList<StreamReadItem> items,
        ulong? exclusiveHead = null,
        ulong? countFrom = null
    )
    {
        var next = offset;
        var count = 0UL;
        var contiguous = true;

        foreach (var item in items)
        {
            if (!FitzEventStreamPatternOffsets.Matches(EventStreamAddress.Parse(item.Route), pattern))
                throw new InvalidOperationException("Fitz returned a record outside the observed source pattern.");

            ulong first;
            ulong last;

            switch (item.Kind)
            {
                case StreamReadItemKind.Event when item.Record is { } record:
                    if (record.Route != item.Route)
                        throw new InvalidOperationException("Fitz returned conflicting source routes for one record.");
                    first = last = FitzEventStreamPatternOffsets.GetPatternOffset(pattern, record.Offset,
                        record.AreaOffset, record.RealmOffset);
                    break;
                case StreamReadItemKind.Filtered when item.Record is null:
                    first = last = item.Offset;
                    contiguous = false;
                    break;
                case StreamReadItemKind.FilteredRange when item.Record is null:
                    first = item.FromOffset;
                    last = item.ToOffset;
                    contiguous = false;
                    break;
                default:
                    throw new InvalidOperationException("Fitz returned a malformed source entry.");
            }


            if (first < next || last < first)
                throw new InvalidOperationException("Fitz returned nonmonotonic source progress.");

            if (first != next)
                contiguous = false;


            if (item.Kind == StreamReadItemKind.Event && first >= (countFrom ?? offset) &&
                (exclusiveHead is null || first < exclusiveHead))
            {
                count++;
            }

            next = checked(last + 1);
        }


        return (count, contiguous, next);
    }

    /// <inheritdoc />
    public async ValueTask AppendAsync(
        EventStreamAddress stream,
        ulong expectedStreamPosition,
        IReadOnlyList<DomainEvent> events,
        CancellationToken ct = default
    )
    {
        var telemetryStarted = PortiaTelemetry.StartTimestamp();
        var telemetryOutcome = "fault";
        var telemetryCount = 0;

        try
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(events);
            ct.ThrowIfCancellationRequested();
            DomainEventValidation.ValidateBatch(events);

            if (events.Count == 0)
            {
                telemetryOutcome = "success";
                return;
            }

            var route = stream.ToString();
            var streamMetadata = Encoding.UTF8.GetBytes(route);
            var batch = new (ReadOnlyMemory<byte> Body, string? Discriminator)[events.Count];

            for (var index = 0; index < batch.Length; index++)
            {
                var domainEvent = events[index];
                batch[index] = _serializer is JsonDomainEventSerializer json
                    ? (json.Serialize(domainEvent, out var discriminator), EncodeDiscriminator(discriminator))
                    : (_serializer.Serialize(domainEvent), null);
            }

            var appends = _appends();
            IStreamSession session;

            try
            {
                session = await appends.BeginAsync(route, ct: ct).ConfigureAwait(false);
            }
            catch (StreamException ex) when (
                ex.DomainCode == FitzErrorCodes.StreamSessionAlreadyActive)
            {
                throw new EventStreamConcurrencyException(
                    $"A stream in area '{stream.Area}' already has an active append session.", ex);
            }


            Exception? writeFailure = null;
            var commitRequested = false;

            try
            {
                for (var index = 0; index < batch.Length; index++)
                {
                    var expectedOffset = checked(expectedStreamPosition + (ulong)index);
                    _ = await session.AppendAsync(
                        expectedOffset,
                        batch[index].Body,
                        streamMetadata,
                        batch[index].Discriminator,
                        ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                commitRequested = true;
                await session.CommitAsync(StreamCommitMode.Sync, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                writeFailure = ex;
                await RollbackAsync(session).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                catch when (writeFailure is not null)
                {
                    // Cleanup must not replace the append/commit failure seen by the caller.
                }
                catch (Exception exception)
                {
                    // Fitz confirmed the commit. Report cleanup failure separately so callers can
                    // clear their pending batch instead of retrying an append that already exists.
                    PortiaTelemetry.RecordRunnerFault(nameof(FitzEventStore), RunnerFaultStage.Cleanup,
                        exception, _logger);
                }
            }


            if (writeFailure is not null)
            {
                // A pre-send failure rules out a commit from this attempt.
                if (FitzRequestOutcome.WasNotSent(writeFailure))
                    ExceptionDispatchInfo.Throw(writeFailure);

                var conflict = writeFailure is StreamException { DomainCode: FitzErrorCodes.StreamConcurrencyConflict };
                var confirmed = !ct.IsCancellationRequested && (conflict || commitRequested) &&
                                await ConfirmsBatchAsync(appends, route, streamMetadata, expectedStreamPosition, batch, ct)
                                    .ConfigureAwait(false);

                if (!confirmed)
                {
                    if (conflict)
                    {
                        throw new EventStreamConcurrencyException(
                            $"A stream in area '{stream.Area}' is not at the expected physical stream position "
                            + $"'{expectedStreamPosition}'.", writeFailure);
                    }

                    if (commitRequested)
                    {
                        var unknown = new EventStreamCommitUnknownException(
                            $"The commit outcome for a stream in area '{stream.Area}' could not be confirmed.",
                            writeFailure);

                        if (writeFailure is OperationCanceledException && ct.IsCancellationRequested)
                            throw new OperationCanceledException(unknown.Message, unknown, ct);

                        throw unknown;
                    }

                    ExceptionDispatchInfo.Throw(writeFailure);
                }
            }

            telemetryCount = events.Count;
            telemetryOutcome = "success";
        }
        catch (Exception exception)
        {
            telemetryOutcome = exception is EventStreamCommitUnknownException or
                OperationCanceledException { InnerException: EventStreamCommitUnknownException }
                ? "unknown"
                : PortiaTelemetry.ExceptionOutcome(exception, ct);
            throw;
        }
        finally
        {
            PortiaTelemetry.EventStoreFinished(telemetryStarted, "append", "stream",
                telemetryOutcome, telemetryCount);
        }
    }

    // Read the occupied offsets after releasing the append session. Only the complete encoded
    // batch at those offsets confirms a prior commit. A matching prefix cannot settle the save.
    // Read on the append connection: on another one, the read could overtake a commit still in flight.
    static async ValueTask<bool> ConfirmsBatchAsync(
        IStreamClient streams,
        string route,
        byte[] streamMetadata,
        ulong offset,
        (ReadOnlyMemory<byte> Body, string? Discriminator)[] batch,
        CancellationToken ct
    )
    {
        try
        {
            var index = 0;

            while (index < batch.Length)
            {
                var limit = Math.Min(ReadPageSize, (ulong)(batch.Length - index));
                var page = await ReadBatchAsync(streams, route, offset, limit, ct: ct).ConfigureAwait(false);

                if (page.Items.Count == 0 || (ulong)page.Items.Count > limit)
                    return false;


                foreach (var item in page.Items)
                {
                    if (item.Kind != StreamReadItemKind.Event || item.Record is not { } record ||
                        record.Offset != offset || record.Route != route ||
                        record.Metadata is not { } metadata || !metadata.Span.SequenceEqual(streamMetadata) ||
                        !record.Body.Span.SequenceEqual(batch[index].Body.Span))
                    {
                        return false;
                    }

                    offset = checked(offset + 1);
                    index++;
                }

                if (index < batch.Length && page.CaughtUp)
                    return false;
            }


            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // A confirmation read failure leaves the original write outcome unresolved.
            return false;
        }
    }

    // Both reads share this page loop. Only a null source, record mapping, and next-page offset
    // math record a fault; resolving the initial route and offset leaves the outcome untouched.
    async IAsyncEnumerable<T> ReadPagesAsync<T>(
        object? source,
        string sourceName,
        string telemetryTarget,
        Func<(string Route, ulong StartOffset, FitzEventCursor.Binding? Binding)> open,
        Func<StreamReadItem, ulong, FitzEventCursor.Binding, T> map,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        var telemetryStarted = PortiaTelemetry.StartTimestamp();
        var telemetryOutcome = "success";
        var telemetryCount = 0;

        try
        {
            if (source is null)
            {
                telemetryOutcome = "fault";
                throw new ArgumentNullException(sourceName);
            }

            var (route, startOffset, binding) = open();
            var nextOffset = startOffset;

            if (source is EventStreamPattern pattern && pattern.Scope == EventStreamPatternScope.Resource)
            {
                var metadata = await _streams.MetadataAsync(route, ct).ConfigureAwait(false);
                var tail = metadata.RecordCount == 0 ? 0 : checked(metadata.LastOffset + 1);

                if (startOffset < metadata.FirstOffset || startOffset > tail)
                    throw new InvalidEventCursorException();
            }

            IAsyncEnumerator<StreamReadBatch> batches;

            try
            {
                batches = _streams.ReadAsync(route, startOffset, StreamReadMode.Replay,
                    new StreamReadOptions { BatchSize = ReadPageSize, MaxBytes = ReadByteBudget }, ct).GetAsyncEnumerator(ct);
            }
            catch (Exception ex)
            {
                telemetryOutcome = PortiaTelemetry.ExceptionOutcome(ex, ct);
                throw;
            }


            await using var ownedBatches = batches.ConfigureAwait(false);

            while (true)
            {
                StreamReadBatch page;

                try
                {
                    if (!await batches.MoveNextAsync().ConfigureAwait(false))
                        yield break;

                    page = batches.Current;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    telemetryOutcome = "canceled";
                    throw;
                }
                catch
                {
                    telemetryOutcome = "fault";
                    throw;
                }


                foreach (var item in page.Items)
                {
                    T result;

                    try
                    {
                        result = map(item, nextOffset, binding ??= FitzEventCursor.Bind(route));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        telemetryOutcome = "canceled";
                        throw;
                    }
                    catch
                    {
                        telemetryOutcome = "fault";
                        throw;
                    }


                    telemetryCount++;
                    yield return result;
                    nextOffset++;
                }


                if (page.CaughtUp)
                {
                    if (source is EventStreamPattern { Scope: not EventStreamPatternScope.Resource } progressPattern)
                    {
                        if (telemetryCount > 0)
                        {
                            VerifyPosition(route, nextOffset);
                        }
                        else if (startOffset > 0 && !IsVerifiedPosition(route, startOffset))
                        {
                            var cursorBinding = binding ??= FitzEventCursor.Bind(route);
                            var progress = await GetProgressAsync(progressPattern, cursorBinding.Encode(startOffset), ct)
                                .ConfigureAwait(false);

                            if ((progress.SourcePosition is null && progress.IsCaughtUp is null) ||
                                (progress.SourcePosition is { } sourcePosition &&
                                 cursorBinding.Decode(sourcePosition) < startOffset))
                            {
                                throw new InvalidEventCursorException();
                            }

                            VerifyPosition(route, startOffset);
                        }
                    }

                    yield break;
                }


                if (page.NextOffset <= startOffset)
                    throw new InvalidOperationException("Fitz returned a batch without advancing its position.");

                startOffset = page.NextOffset;
            }
        }
        finally
        {
            PortiaTelemetry.EventStoreFinished(telemetryStarted, "read", telemetryTarget,
                telemetryOutcome, telemetryCount);
        }
    }

    ValueTask<StreamReadBatch> ReadBatchAsync(
        string route,
        ulong offset,
        ulong limit,
        StreamFilterSet? filter = null,
        CancellationToken ct = default
    ) => ReadBatchAsync(_streams, route, offset, limit, filter, ct);

    static async ValueTask<StreamReadBatch> ReadBatchAsync(
        IStreamClient streams,
        string route,
        ulong offset,
        ulong limit,
        StreamFilterSet? filter = null,
        CancellationToken ct = default
    )
    {
        var options = new StreamReadOptions { BatchSize = limit, MaxBytes = ReadByteBudget, Filter = filter };
        return await streams.ReadAsync(route, offset, StreamReadMode.Replay, options, ct)
            .FirstAsync(ct).ConfigureAwait(false);
    }

    static EventCursor Cursor(EventStreamPattern pattern, ulong offset) =>
        FitzEventCursor.Encode(pattern.ToString(), offset);

    static bool TryGetPatternHead(
        StreamMetadata metadata,
        EventStreamPattern pattern,
        out ulong head
    )
    {
        var scope = pattern.Scope == EventStreamPatternScope.Area
            ? StreamMetadataScope.Area
            : StreamMetadataScope.Realm;
        var supported = metadata.IsSupported && metadata.Scope == scope && metadata.NextOffset.HasValue;
        head = supported ? metadata.NextOffset!.Value : 0;
        return supported;
    }

    void VerifyPosition(string route, ulong position) => _verifiedPositions.Verify(route, position);

    bool IsVerifiedPosition(string route, ulong position) =>
        _verifiedPositions.Contains(route, position);

    static async Task RollbackAsync(IStreamSession session)
    {
        try
        {
            await session.RollbackAsync().ConfigureAwait(false);
        }
        catch
        {
            // Preserve the append or commit failure that caused the rollback.
        }
    }
}
