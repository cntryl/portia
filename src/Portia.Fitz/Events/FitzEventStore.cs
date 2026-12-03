using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Persists aggregate event histories in Fitz streams.
/// </summary>
public sealed class FitzEventStore : IEventStore, IDomainEventNotifier, IDomainEventProgressReader, IDomainEventCursorComparer
{
    const ulong ReadPageSize = 1024;
    const ulong ProgressReadByteBudget = 256 * 1024;
    readonly TimeProvider _clock;
    readonly ILogger<FitzEventStore>? _logger;
    readonly IDomainEventSerializer _serializer;
    readonly IStreamClient _streams;
    readonly Lock _subscriptionsGate = new();
    readonly Dictionary<string, SharedWakeupSubscription> _subscriptions = [];

    // Realm and area positions this store has seen inside the source, per pattern route. Older brokers
    // expose no realm or area head, so an empty read cannot tell a caught-up cursor from one beyond the
    // source without a probe. A position at or below one already seen needs no probe. The source never
    // moves a seen position beyond its head; losing broker data underneath a running process is not
    // detected here.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, ulong> _verifiedPositions =
        new(StringComparer.Ordinal);

    ITimer? _connectionWatch;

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
    )
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(serializer);

        _streams = streams;
        _serializer = serializer;
        _logger = logger;
        _clock = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    ///     Watches the client connection and wakes every subscription after it reconnects. Fitz restores
    ///     subscriptions silently, so commits made while disconnected raise no notification; a wakeup makes
    ///     each subscriber re-read durable state instead of waiting for its backstop.
    /// </summary>
    internal IDisposable WatchConnection(Func<ConnectionState> state, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var period = interval ?? TimeSpan.FromMilliseconds(500);
        var interrupted = 0;
        // The store holds the timer so it lives as long as the store's subscriptions do.
        return _connectionWatch = _clock.CreateTimer(_ =>
        {
            if (state() != ConnectionState.Authenticated)
                _ = Interlocked.Exchange(ref interrupted, 1);
            else if (Interlocked.Exchange(ref interrupted, 0) == 1)
                SignalGap();
        }, null, period, period);
    }

    /// <summary>Wakes every shared subscription, as if each had received a commit.</summary>
    internal void SignalGap()
    {
        SharedWakeupSubscription[] subscriptions;

        lock (_subscriptionsGate)
            subscriptions = [.. _subscriptions.Values];

        foreach (var subscription in subscriptions)
            subscription.Wake();
    }

    /// <inheritdoc />
    public async ValueTask<IDomainEventSubscription> SubscribeAsync(
        EventStreamPattern pattern,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);
        // One broker subscription per realm keeps wildcard registrations proportional to tenants.
        var route = $"stream://{pattern.Realm}/*/*";

        while (true)
        {
            SharedWakeupSubscription.Subscription subscription;
            SharedWakeupSubscription? start = null;
            Task? closing = null;

            lock (_subscriptionsGate)
            {
                if (_subscriptions.TryGetValue(route, out var wakeups))
                {
                    if (!wakeups.TrySubscribe(pattern, out subscription, out closing) && closing is null)
                    {
                        wakeups = new SharedWakeupSubscription(this, route);
                        _subscriptions[route] = wakeups;
                        subscription = wakeups.Subscribe(pattern);
                        start = wakeups;
                    }
                }
                else
                {
                    wakeups = new SharedWakeupSubscription(this, route);
                    _subscriptions[route] = wakeups;
                    subscription = wakeups.Subscribe(pattern);
                    start = wakeups;
                }
            }

            if (closing is not null)
            {
                await closing.WaitAsync(ct).ConfigureAwait(false);
                lock (_subscriptionsGate)
                {
                    if (_subscriptions.TryGetValue(route, out var wakeups) &&
                        wakeups.Closed == closing)
                    {
                        _ = _subscriptions.Remove(route);
                    }
                }

                continue;
            }

            start?.Start();

            try
            {
                await subscription.StartedAsync(ct).ConfigureAwait(false);
                return subscription;
            }
            catch
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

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
            () => (stream.ToString(), fromOffset),
            (item, nextOffset) =>
            {
                var record = item.Record ?? throw new InvalidOperationException(
                    $"A Fitz stream in area '{stream.Area}' contains a gap at offset '{item.Offset}'.");
                var expectedOffset = nextOffset;

                if (record.Offset != expectedOffset)
                {
                    throw new InvalidOperationException(
                        $"Fitz stream offset '{record.Offset}' does not match expected offset '{expectedOffset}'.");
                }

                var ev = _serializer.Deserialize(record.Body);
                DomainEventValidation.Validate(ev);
                return new DomainEventRecord(stream, ev, record.Offset, FitzEventCursor.Encode(stream.ToString(), checked(record.Offset + 1)));
            },
            ct);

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

        var offset = FitzEventCursor.Decode(cursor, pattern.ToString());

        return ReadPagesAsync(
            pattern,
            nameof(pattern),
            "pattern",
            () => (pattern.ToString(), offset),
            (item, nextOffset) =>
            {
                var record = item.Record ?? throw new InvalidOperationException(
                    $"A Fitz stream pattern read contains a gap at offset '{item.Offset}'.");
                var metadata = record.Metadata ?? throw new InvalidOperationException(
                    "A Portia Fitz record does not contain its concrete stream route.");
                var stream = EventStreamAddress.Parse(Encoding.UTF8.GetString(metadata.Span));

                if (stream != EventStreamAddress.Parse(record.Route))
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
                return new DomainEventRecord(stream, ev, record.Offset, Cursor(pattern, checked(scopeOffset + 1)));
            },
            ct);
    }

    /// <inheritdoc />
    public int Compare(EventStreamPattern pattern, EventCursor left, EventCursor right)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (pattern.IsTenantTemplate)
            throw new ArgumentException("Bind the source pattern's tenant before comparing cursors.", nameof(pattern));

        return FitzEventCursor.Decode(left, pattern.ToString()).CompareTo(FitzEventCursor.Decode(right, pattern.ToString()));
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
                        Math.Min(head - offset, ReadPageSize), maxBytes: ProgressReadByteBudget, ct: ct)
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
                    Math.Min(patternHead - offset, ReadPageSize),
                    maxBytes: ProgressReadByteBudget, ct: ct)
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
        var legacyPage = await ReadBatchAsync(pattern.ToString(), offset, ReadPageSize,
                maxBytes: ProgressReadByteBudget, ct: ct)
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
        var preceding = await ReadBatchAsync(pattern.ToString(), offset - 1, 1,
            maxBytes: ProgressReadByteBudget, ct: ct).ConfigureAwait(false);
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
            var batch = new ReadOnlyMemory<byte>[events.Count];

            for (var index = 0; index < batch.Length; index++)
                batch[index] = _serializer.Serialize(events[index]);


            IStreamSession session;

            try
            {
                session = await _streams.BeginAsync(route, ct: ct).ConfigureAwait(false);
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
                        batch[index],
                        streamMetadata,
                        ct: ct).ConfigureAwait(false);
                }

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


            // The request gate refuses before sending, so a refused commit was never applied. Reporting
            // it as unknown would also issue a confirmation read into the same full queue.
            if (writeFailure is RequestQueueFullException)
                ExceptionDispatchInfo.Throw(writeFailure);

            if (writeFailure is not null)
            {
                var conflict = writeFailure is StreamException { DomainCode: FitzErrorCodes.StreamConcurrencyConflict };
                var confirmed = !ct.IsCancellationRequested && (conflict || commitRequested) &&
                                await ConfirmsBatchAsync(route, streamMetadata, expectedStreamPosition, batch, ct)
                                    .ConfigureAwait(false);

                if (!confirmed)
                {
                    if (conflict)
                    {
                        throw new EventStreamConcurrencyException(
                            $"A stream in area '{stream.Area}' is not at the expected physical stream position "
                            + $"'{expectedStreamPosition}'.", writeFailure);
                    }

                    if (commitRequested && (writeFailure is not OperationCanceledException || !ct.IsCancellationRequested))
                    {
                        throw new EventStreamCommitUnknownException(
                            $"The commit outcome for a stream in area '{stream.Area}' could not be confirmed.",
                            writeFailure);
                    }

                    ExceptionDispatchInfo.Throw(writeFailure);
                }
            }

            telemetryCount = events.Count;
            telemetryOutcome = "success";

            if (ProcessingObservation.IsEnabled)
            {
                try
                {
                    foreach (var ev in events)
                    {
                        ProcessingObservation.Record("event", route, ev.Metadata.EventId.ToString(),
                            ev.Metadata.ExecutionId?.ToString(), "committed");
                    }
                }
                catch (Exception exception)
                {
                    PortiaTelemetry.RecordRunnerFault(nameof(FitzEventStore), RunnerFaultStage.Cleanup, exception,
                        _logger);
                }
            }
        }
        catch (Exception exception)
        {
            telemetryOutcome = exception is EventStreamCommitUnknownException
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
    async ValueTask<bool> ConfirmsBatchAsync(
        string route,
        byte[] streamMetadata,
        ulong offset,
        ReadOnlyMemory<byte>[] batch,
        CancellationToken ct
    )
    {
        try
        {
            var index = 0;

            while (index < batch.Length)
            {
                var limit = Math.Min(ReadPageSize, (ulong)(batch.Length - index));
                var page = await ReadBatchAsync(route, offset, limit, ct: ct).ConfigureAwait(false);

                if (page.Items.Count == 0 || (ulong)page.Items.Count > limit)
                    return false;


                foreach (var item in page.Items)
                {
                    if (item.Kind != StreamReadItemKind.Event || item.Record is not { } record ||
                        record.Offset != offset || record.Route != route ||
                        record.Metadata is not { } metadata || !metadata.Span.SequenceEqual(streamMetadata) ||
                        !record.Body.Span.SequenceEqual(batch[index].Span))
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
    async IAsyncEnumerable<DomainEventRecord> ReadPagesAsync(
        object? source,
        string sourceName,
        string telemetryTarget,
        Func<(string Route, ulong StartOffset)> open,
        Func<StreamReadItem, ulong, DomainEventRecord> map,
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

            var (route, startOffset) = open();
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
                    new StreamReadOptions { BatchSize = ReadPageSize }, ct).GetAsyncEnumerator(ct);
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
                    DomainEventRecord result;

                    try
                    {
                        result = map(item, nextOffset);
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
                            var progress = await GetProgressAsync(progressPattern, Cursor(progressPattern, startOffset), ct)
                                .ConfigureAwait(false);

                            if ((progress.SourcePosition is null && progress.IsCaughtUp is null) ||
                                (progress.SourcePosition is { } sourcePosition &&
                                 FitzEventCursor.Decode(sourcePosition, progressPattern.ToString()) < startOffset))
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

    async ValueTask<StreamReadBatch> ReadBatchAsync(
        string route,
        ulong offset,
        ulong limit,
        ulong? maxBytes = null,
        CancellationToken ct = default
    )
    {
        var options = new StreamReadOptions { BatchSize = limit, MaxBytes = maxBytes };
        return await _streams.ReadAsync(route, offset, StreamReadMode.Replay, options, ct)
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

    void VerifyPosition(string route, ulong position) =>
        _verifiedPositions.AddOrUpdate(route, position, (_, existing) => Math.Max(existing, position));

    bool IsVerifiedPosition(string route, ulong position) =>
        _verifiedPositions.TryGetValue(route, out var verified) && position <= verified;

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

    Task Release(SharedWakeupSubscription wakeups)
    {
        Task closing;

        lock (_subscriptionsGate)
        {
            if (!wakeups.Release())
                return Task.CompletedTask;

            closing = wakeups.Close();
        }

        return RemoveAfterCloseAsync(wakeups, closing);
    }

    async Task RemoveAfterCloseAsync(SharedWakeupSubscription wakeups, Task closing)
    {
        try
        {
            await closing.ConfigureAwait(false);
        }
        finally
        {
            lock (_subscriptionsGate)
            {
                if (_subscriptions.TryGetValue(wakeups.Pattern, out var current) &&
                    ReferenceEquals(current, wakeups))
                {
                    _ = _subscriptions.Remove(wakeups.Pattern);
                }
            }
        }
    }

    // One broker subscription per tenant realm, shared by every pattern subscribed in that realm. Each
    // pattern has its own wake-up signal: a commit wakes the patterns its concrete route matches, and a
    // gap (overflow, resubscription, reconnect) or an unrecognized route wakes them all.
    sealed class SharedWakeupSubscription : IAsyncDisposable
    {
        readonly CancellationTokenSource _lifetime = new();
        readonly FitzEventStore _owner;
        readonly Lock _gate = new();
        readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly Dictionary<string, Signal> _signals = [with(StringComparer.Ordinal)];
        Exception? _failure;
        bool _closed;
        Task? _closeTask;
        TaskCompletionSource? _pump;
        Task _run = Task.CompletedTask;
        FitzWakeupSubscription<StreamCommitEvent>? _wakeups;
        int _logicalSubscribers;

        public SharedWakeupSubscription(FitzEventStore owner, string pattern)
        {
            _owner = owner;
            Pattern = pattern;
        }

        public string Pattern { get; }

        public void Start()
        {
            lock (_gate)
                _run = RunAsync();
        }

        public Subscription Subscribe(EventStreamPattern pattern)
        {
            lock (_gate)
            {
                if (_closed || _failure is not null)
                    throw new InvalidOperationException("The shared Fitz subscription is no longer available.");

                return NewSubscription(pattern);
            }
        }

        public Task? Closed
        {
            get
            {
                lock (_gate)
                    return _closed ? _closeTask : null;
            }
        }

        public bool TrySubscribe(EventStreamPattern pattern, out Subscription subscription, out Task? closing)
        {
            lock (_gate)
            {
                if (!_closed && _failure is null)
                {
                    subscription = NewSubscription(pattern);
                    closing = null;
                    return true;
                }

                subscription = null!;
                closing = _closed ? _closeTask : null;
                return false;
            }
        }

        // Called under _gate.
        Subscription NewSubscription(EventStreamPattern pattern)
        {
            var key = pattern.ToString();

            if (!_signals.TryGetValue(key, out var signal))
                _signals[key] = signal = new Signal(pattern);

            return new Subscription(this, signal, signal.Version);
        }

        public bool Release()
        {
            TaskCompletionSource[] waiting;

            lock (_gate)
            {
                if (_closed)
                    return false;

                _ = Interlocked.Decrement(ref _logicalSubscribers);

                if (Volatile.Read(ref _logicalSubscribers) != 0)
                    return false;

                _closed = true;
                waiting = [.. _signals.Values.Select(signal => signal.Changed)];
            }

            foreach (var changed in waiting)
                _ = changed.TrySetResult();

            return true;
        }

        public Task StartedAsync(CancellationToken ct) => _started.Task.WaitAsync(ct);

        public Task Close()
        {
            lock (_gate)
                return _closeTask ??= CloseAsync();
        }

        async Task CloseAsync()
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);

            FitzWakeupSubscription<StreamCommitEvent>? wakeups;
            lock (_gate)
                wakeups = _wakeups;

            if (wakeups is not null)
                await wakeups.DisposeAsync().ConfigureAwait(false);
            else
                await _run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task RunAsync()
        {
            FitzWakeupSubscription<StreamCommitEvent>? wakeups = null;

            try
            {
                wakeups = await FitzWakeupSubscription<StreamCommitEvent>.SubscribeAsync(
                        async token => await _owner._streams.SubscribeAsync(Pattern, token).ConfigureAwait(false),
                        "The Fitz stream subscription ended without cancellation.", _lifetime.Token)
                    .ConfigureAwait(false);
                bool closed;

                lock (_gate)
                {
                    closed = _closed;

                    if (!closed)
                        _wakeups = wakeups;
                }

                if (closed)
                {
                    await wakeups.DisposeAsync().ConfigureAwait(false);
                    _ = _started.TrySetCanceled(_lifetime.Token);
                    return;
                }

                _ = _started.TrySetResult();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                _ = _started.TrySetCanceled(_lifetime.Token);
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }

        public ValueTask DisposeAsync() => new(Close());

        void EnsurePump()
        {
            TaskCompletionSource? reservation;

            lock (_gate)
            {
                if (_pump is not null || _closed || _failure is not null)
                    return;

                _pump = reservation = NewSignal();
            }

            _ = PumpAsync(reservation);
        }

        async Task PumpAsync(TaskCompletionSource reservation)
        {
            try
            {
                FitzWakeupSubscription<StreamCommitEvent>? wakeups;
                lock (_gate)
                    wakeups = _wakeups;

                if (wakeups is null)
                    return;

                var routes = new List<string>();
                var gap = false;
                await wakeups.WaitAsync(_lifetime.Token, commit =>
                    {
                        routes.Add(commit.Route);
                        gap |= commit.NotificationGap is not null;
                    }, () => gap = true)
                    .ConfigureAwait(false);
                Broadcast(gap ? null : routes);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_pump, reservation))
                        _pump = null;
                }

                _ = reservation.TrySetResult();
            }
        }

        internal void Wake() => Broadcast(null);

        // Null routes mean a gap: every pattern may have missed commits.
        void Broadcast(List<string>? routes)
        {
            var woken = new List<TaskCompletionSource>();

            lock (_gate)
            {
                if (_closed)
                    return;

                foreach (var signal in _signals.Values)
                {
                    if (routes is not null && !routes.Exists(route => Matches(route, signal.Pattern)))
                        continue;

                    checked
                    {
                        signal.Version++;
                    }

                    woken.Add(signal.Changed);
                    signal.Changed = NewSignal();
                }
            }

            foreach (var changed in woken)
                _ = changed.TrySetResult();
        }

        static bool Matches(string route, EventStreamPattern pattern)
        {
            try
            {
                return FitzEventStreamPatternOffsets.Matches(EventStreamAddress.Parse(route), pattern);
            }
            catch (FormatException)
            {
                // A route the store cannot read could belong to any pattern, so it wakes them all.
                return true;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        void Fail(Exception exception)
        {
            TaskCompletionSource[] waiting;

            lock (_gate)
            {
                if (_closed)
                    return;

                _failure = exception;
                waiting = [.. _signals.Values.Select(signal => signal.Changed)];
            }

            _ = _started.TrySetException(exception);

            foreach (var changed in waiting)
                _ = changed.TrySetResult();
        }

        public void Wait(Signal signal, ref long version, out Task changed, out Exception? failure, out bool closed)
        {
            lock (_gate)
            {
                failure = _failure;
                closed = _closed;

                if (_closed)
                {
                    changed = _pump?.Task ?? _closeTask ?? _run;
                    return;
                }

                if (version < signal.Version)
                {
                    version = signal.Version;
                    changed = Task.CompletedTask;
                    return;
                }

                changed = _pump is null
                    ? signal.Changed.Task
                    : Task.WhenAny(signal.Changed.Task, _pump.Task);
            }

            EnsurePump();
        }

        static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal sealed class Signal(EventStreamPattern pattern)
        {
            internal EventStreamPattern Pattern { get; } = pattern;
            internal long Version { get; set; }
            internal TaskCompletionSource Changed { get; set; } = NewSignal();
        }

        public sealed class Subscription : IDomainEventSubscription
        {
            readonly SharedWakeupSubscription _owner;
            readonly Signal _signal;
            readonly SemaphoreSlim _wait = new(1, 1);
            long _observedVersion;
            int _disposed;

            public Subscription(SharedWakeupSubscription owner, Signal signal, long observedVersion)
            {
                _owner = owner;
                _signal = signal;
                _observedVersion = observedVersion;
                _ = Interlocked.Increment(ref _owner._logicalSubscribers);
            }

            public Task StartedAsync(CancellationToken ct) => _owner.StartedAsync(ct);

            public async ValueTask WaitAsync(CancellationToken ct = default)
            {
                await _wait.WaitAsync(ct).ConfigureAwait(false);

                try
                {
                    while (true)
                    {
                        _owner.Wait(_signal, ref _observedVersion, out var changed, out var failure, out var closed);

                        if (closed)
                        {
                            await changed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                            return;
                        }

                        if (ReferenceEquals(changed, Task.CompletedTask))
                            return;

                        if (failure is not null)
                            ExceptionDispatchInfo.Capture(failure).Throw();

                        await changed.WaitAsync(ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _ = _wait.Release();
                }
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return ValueTask.CompletedTask;

                return new ValueTask(_owner._owner.Release(_owner));
            }
        }
    }
}
