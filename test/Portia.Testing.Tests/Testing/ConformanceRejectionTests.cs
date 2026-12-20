using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>
///     Verifies that the public conformance suites actually fail a broken adapter. Portia ships these
///     for third-party stores to run against themselves, so a rejection path that never executes is a
///     suite that silently certifies an implementation which would lose or replay events in production.
///     Each case here breaks exactly one invariant and expects the matching violation.
/// </summary>
public sealed class ConformanceRejectionTests
{
    /// <summary>The single deduplication guarantee a defective probe breaks.</summary>
    public enum DeduplicationDefect
    {
        /// <summary>Breaks nothing; the positive control.</summary>
        None,

        /// <summary>Reports a never-before-seen event as already executed.</summary>
        ReportsFirstAsDuplicate,

        /// <summary>Runs the effect again for an event it already executed.</summary>
        ExecutesSequentialDuplicate,

        /// <summary>Lets more than one concurrent attempt through for one event.</summary>
        LosesConcurrentRace,

        /// <summary>Keeps its record of executed events only in memory.</summary>
        ForgetsAfterReopen,

        /// <summary>Checks then marks without ever yielding, so it only races when callers are truly concurrent.</summary>
        LosesSynchronousRace
    }

    /// <summary>How a hand-written projection store coordinates two writers of one checkpoint.</summary>
    public enum ProjectionStoreShape
    {
        /// <summary>Refuses the stale writer but rolls the winner's committed batch back too.</summary>
        DiscardsWinner,

        /// <summary>Compares the expected checkpoint when a batch opens and never again at commit.</summary>
        ChecksCheckpointOnlyAtBegin,

        /// <summary>A conformant store that holds an exclusive lock from opening a batch until it ends.</summary>
        LocksAtBegin,

        /// <summary>Keys data and checkpoints by component and generation only, ignoring the stream pattern.</summary>
        KeysByComponentAndGeneration,

        /// <summary>Keys data and checkpoints by realm and area, ignoring the pattern's resource.</summary>
        KeysWithoutResource
    }

    /// <summary>The single event-store invariant a defective probe breaks.</summary>
    public enum StoreDefect
    {
        /// <summary>Breaks nothing; the positive control.</summary>
        None,

        /// <summary>Yields a record for a stream that was never appended to.</summary>
        ReturnsRecordsForAbsentStream,

        /// <summary>Silently drops one appended record from a stream read.</summary>
        DropsAppendedRecords,

        /// <summary>Reports resource offsets that do not start at zero.</summary>
        ShiftsResourceOffsets,

        /// <summary>Returns a stream's records in reverse append order.</summary>
        ReordersRecords,

        /// <summary>Labels each record with a stream other than the one it was appended to.</summary>
        ReportsForeignStream,

        /// <summary>Replays a stream from the beginning however far in the caller asked to resume.</summary>
        IgnoresFromOffset,

        /// <summary>Appends regardless of the expected stream position.</summary>
        AcceptsStaleAppend,

        /// <summary>Rejects an expected position behind the stream but appends at one ahead of it.</summary>
        AcceptsAppendAheadOfStream,

        /// <summary>Rejects a stale append with its own exception type instead of the shared one.</summary>
        ThrowsAdapterExceptionOnConflict,

        /// <summary>Throws the right conflict but keeps the rejected events anyway.</summary>
        WritesDespiteConflict,

        /// <summary>Returns only one stream from a read that spans the whole area.</summary>
        PatternReadMissesStreams,

        /// <summary>Resumes from the start instead of rejecting a cursor it cannot interpret.</summary>
        PatternReadRestartsUnreadableCursor,

        /// <summary>Reports an unreadable cursor with a generic argument failure.</summary>
        PatternReadThrowsGenericCursorFailure,

        /// <summary>Omits the area offset a projector checkpoints against.</summary>
        PatternReadOmitsAreaOffset,

        /// <summary>Returns pattern records whose scope offsets do not ascend.</summary>
        PatternReadIsUnordered,

        /// <summary>Returns another realm's streams in the same area from a pattern read.</summary>
        PatternReadIgnoresRealm,

        /// <summary>Returns every area in the realm from a pattern read that names one area.</summary>
        PatternReadIgnoresArea,

        /// <summary>Resumes a pattern read with the right payloads but a different event identity.</summary>
        PatternReadResumesWithForeignIdentity,

        /// <summary>Returns a pattern read grouped by stream instead of in append order.</summary>
        PatternReadGroupsByStream,

        /// <summary>Issues every record after the first the first record's cursor.</summary>
        PatternReadRepeatsFirstCursor,

        /// <summary>Replaces original business data with a constant.</summary>
        CorruptsPayload,

        /// <summary>Substitutes a different event type.</summary>
        SubstitutesType,

        /// <summary>Rewrites original occurrence times consistently across reads.</summary>
        RewritesMetadata,

        /// <summary>Rewrites business data only on pattern reads.</summary>
        CorruptsPatternPayload,

        /// <summary>Rewrites business data only on stream offset resumes.</summary>
        CorruptsOffsetPayload,

        /// <summary>Rewrites business data only on issued cursor resumes.</summary>
        CorruptsCursorPayload,

        /// <summary>Checks the expected position and appends in two separate steps.</summary>
        LosesConcurrentAppendRace
    }

    /// <summary>
    ///     Verifies that every event-store invariant the suite claims to check is one it will genuinely
    ///     reject: read coverage and ordering, zero-based contiguous offsets, the concrete source stream,
    ///     resuming from an offset, the shared concurrency exception, a conflict writing nothing, and a
    ///     pattern read that covers the area with ascending scope offsets.
    /// </summary>
    /// <param name="defect">The single invariant the store under test breaks.</param>
    /// <param name="expected">A distinctive fragment of the violation the suite must report.</param>
    [Theory]
    [InlineData(StoreDefect.ReturnsRecordsForAbsentStream, "never written")]
    [InlineData(StoreDefect.DropsAppendedRecords, "Expected 3 appended records")]
    [InlineData(StoreDefect.ShiftsResourceOffsets, "contiguous and zero-based")]
    [InlineData(StoreDefect.ReordersRecords, "preserve append order")]
    [InlineData(StoreDefect.ReportsForeignStream, "reported stream")]
    [InlineData(StoreDefect.IgnoresFromOffset, "records at and after it")]
    [InlineData(StoreDefect.AcceptsStaleAppend, "stale append succeeded")]
    [InlineData(StoreDefect.AcceptsAppendAheadOfStream, "ahead of the stream")]
    [InlineData(StoreDefect.ThrowsAdapterExceptionOnConflict, "EventStreamConcurrencyException")]
    [InlineData(StoreDefect.WritesDespiteConflict, "must write nothing")]
    [InlineData(StoreDefect.PatternReadMissesStreams, "every stream in the area")]
    [InlineData(StoreDefect.PatternReadRestartsUnreadableCursor, "accepted a malformed cursor")]
    [InlineData(StoreDefect.PatternReadThrowsGenericCursorFailure, "raised ArgumentException")]
    [InlineData(StoreDefect.PatternReadOmitsAreaOffset, "resumable cursor")]
    [InlineData(StoreDefect.PatternReadIsUnordered, "append order")]
    [InlineData(StoreDefect.PatternReadIgnoresRealm, "outside the pattern")]
    [InlineData(StoreDefect.PatternReadIgnoresArea, "outside the pattern")]
    [InlineData(StoreDefect.PatternReadResumesWithForeignIdentity, "resume immediately")]
    [InlineData(StoreDefect.PatternReadGroupsByStream, "append order")]
    [InlineData(StoreDefect.PatternReadRepeatsFirstCursor, "resume immediately")]
    [InlineData(StoreDefect.LosesConcurrentAppendRace, "exactly one must win")]
    public async Task ShouldRejectEventStoreProbeGivenOneBrokenInvariant(StoreDefect defect, string expected)
    {
        // Arrange
        var probe = new DefectiveEventStoreProbe(defect);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            EventStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains(expected, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Round-trip checks compare every read path against the original appended payload and metadata.</summary>
    [Theory]
    [InlineData(StoreDefect.CorruptsPayload, "payload")]
    [InlineData(StoreDefect.SubstitutesType, "type")]
    [InlineData(StoreDefect.RewritesMetadata, "metadata")]
    [InlineData(StoreDefect.CorruptsPatternPayload, "payload")]
    [InlineData(StoreDefect.CorruptsOffsetPayload, "payload")]
    [InlineData(StoreDefect.CorruptsCursorPayload, "payload")]
    public async Task ShouldRejectProbeGivenCorruptedOriginalRecords(StoreDefect defect, string expected)
    {
        // Arrange
        var probe = new DefectiveEventStoreProbe(defect);

        // Act
        var error = await Record.ExceptionAsync(() =>
            EventStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(error);
        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Original metadata equality includes attribution and the audit discriminator.</summary>
    [Theory]
    [InlineData("OccurredOnOffset")]
    [InlineData("EventId")]
    [InlineData("AggregateId")]
    [InlineData("AggregateVersion")]
    [InlineData("CorrelationId")]
    [InlineData("CausationId")]
    [InlineData("ExecutionId")]
    [InlineData("Actor")]
    [InlineData("IsAudit")]
    public async Task ShouldRejectProbeGivenRewriteOfEachOriginalMetadataMember(string member)
    {
        // Arrange
        var probe = new DefectiveEventStoreProbe(StoreDefect.RewritesMetadata, member);

        // Act
        var error = await Record.ExceptionAsync(() =>
            EventStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(error);
        Assert.Contains(member == "AggregateVersion" ? "aggregate version" : "metadata", error.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Verifies the positive control for the table above: the same probe with no defect passes, so a
    ///     rejection above is evidence of the injected defect rather than of the harness itself.
    /// </summary>
    [Fact]
    public async Task ShouldAcceptEventStoreProbeGivenNoInjectedDefect()
    {
        // Arrange
        var probe = new DefectiveEventStoreProbe(StoreDefect.None);

        // Act
        var exception = await Record.ExceptionAsync(async () => await EventStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>
    ///     Verifies that the reaction-deduplication suite rejects each way a guard can fail to suppress a
    ///     duplicate: reporting the first execution as a duplicate, losing a concurrent race, and
    ///     forgetting what it had already executed once it reopens.
    /// </summary>
    /// <param name="defect">The single behavior the deduplication guard breaks.</param>
    /// <param name="expected">A distinctive fragment of the violation the suite must report.</param>
    [Theory]
    [InlineData(DeduplicationDefect.ReportsFirstAsDuplicate, "first reaction execution")]
    [InlineData(DeduplicationDefect.ExecutesSequentialDuplicate, "sequential duplicate")]
    [InlineData(DeduplicationDefect.LosesConcurrentRace, "concurrent duplicate")]
    [InlineData(DeduplicationDefect.ForgetsAfterReopen, "after the implementation reopened")]
    [InlineData(DeduplicationDefect.LosesSynchronousRace, "concurrent duplicate")]
    public async Task ShouldRejectDeduplicationProbeGivenOneBrokenGuarantee(
        DeduplicationDefect defect,
        string expected
    )
    {
        // Arrange
        var probe = new DefectiveDeduplicationProbe(defect);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            ReactionDeduplicationConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains(expected, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Verifies the positive control for the deduplication table: an intact guard passes.
    /// </summary>
    [Fact]
    public async Task ShouldAcceptDeduplicationProbeGivenNoInjectedDefect()
    {
        // Arrange
        var probe = new DefectiveDeduplicationProbe(DeduplicationDefect.None);

        // Act
        var exception =
            await Record.ExceptionAsync(async () => await ReactionDeduplicationConformance.VerifyAsync(probe, TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>
    ///     Verifies that the projection-store suite rejects a probe whose live and rebuild identities do
    ///     not describe the same projection — the suite cannot prove generation isolation between two
    ///     unrelated projections, so it must refuse the probe rather than pass vacuously.
    /// </summary>
    /// <param name="rebuildId">The rebuild generation to give the second identity.</param>
    /// <param name="component">The component name to give the second identity.</param>
    [Theory]
    [InlineData(null, "conformance")]
    [InlineData("rebuild-1", "different-component")]
    public async Task ShouldRejectProjectionProbeGivenMismatchedLiveAndRebuildIdentities(
        string? rebuildId,
        string component
    )
    {
        // Arrange
        var probe = new MismatchedIdentityProbe(rebuildId, component);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            ProjectionStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("matching live and rebuild identities", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that a store which refuses a stale writer but never applies the winner's data is
    ///     rejected: a conflict has to leave the winner committed, not roll both writers back.
    /// </summary>
    [Fact]
    public async Task ShouldRejectProjectionProbeGivenConflictDiscardsTheWinner()
    {
        // Arrange
        using var probe = new ShapedProjectionProbe(ProjectionStoreShape.DiscardsWinner);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            ProjectionStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("stale checkpoint conflict", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that a store which compares the expected checkpoint only when a batch opens is
    ///     rejected: two batches opened before either commits would both pass that check, so the later
    ///     commit silently overwrites the earlier one.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public async Task ShouldRejectProjectionProbeGivenCheckpointComparedOnlyWhenBatchOpens(
        int staleOpenDelayMilliseconds)
    {
        // Arrange
        using var probe = new ShapedProjectionProbe(ProjectionStoreShape.ChecksCheckpointOnlyAtBegin,
            staleOpenDelayMilliseconds);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            ProjectionStoreConformance.VerifyAsync(probe, timeout.Token).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("stale projection checkpoint was allowed to commit", exception.Message,
            StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that a store which holds an exclusive lock from opening a batch until the batch ends
    ///     passes without deadlocking, even though the stale writer's open has to wait for the winner.
    /// </summary>
    [Fact]
    public async Task ShouldAcceptProjectionProbeGivenBatchOpenWaitsForAnExclusiveLock()
    {
        // Arrange
        using var probe = new ShapedProjectionProbe(ProjectionStoreShape.LocksAtBegin);

        // Act
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Assert
        await ProjectionStoreConformance.VerifyAsync(probe, timeout.Token);
    }

    /// <summary>
    ///     Verifies that a store keying checkpoints by component and generation alone is rejected: two
    ///     tenants of one projector would share progress, so one tenant skips the other's events.
    /// </summary>
    [Fact]
    public async Task ShouldRejectProjectionProbeGivenCheckpointsIgnoreThePattern()
    {
        // Arrange
        using var probe = new ShapedProjectionProbe(ProjectionStoreShape.KeysByComponentAndGeneration);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            ProjectionStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("independent identity", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that a store keying checkpoints without the pattern's resource is rejected: two resource-scoped
    ///     workloads of one projector would share progress.
    /// </summary>
    [Fact]
    public async Task ShouldRejectProjectionProbeGivenCheckpointsIgnoreTheResource()
    {
        // Arrange
        using var probe = new ShapedProjectionProbe(ProjectionStoreShape.KeysWithoutResource);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            ProjectionStoreConformance.VerifyAsync(probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ConformanceViolationException>(exception);
        Assert.Contains("independent identity", exception.Message, StringComparison.Ordinal);
    }

    sealed class DefectiveEventStoreProbe(StoreDefect defect, string? metadataMember = null)
        : IEventStoreConformanceProbe
    {
        readonly ConcurrentDictionary<EventStreamAddress, byte> _written = new();
        InMemoryEventStore _store = new();

        public string Realm => "portia-conformance";

        public string Area => "rejection";

        public ValueTask ResetAsync(CancellationToken ct = default)
        {
            _store = new InMemoryEventStore();
            _written.Clear();
            return ValueTask.CompletedTask;
        }

        public ValueTask<IEventStore> OpenAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IEventStore>(defect == StoreDefect.None
                ? _store
                : new DefectiveEventStore(_store, defect, Realm, Area, _written, metadataMember));
    }

    // One decorator, one defect at a time: everything else delegates to a store the suite already
    // accepts, so a rejection can only come from the injected defect.
    sealed class DefectiveEventStore(
        InMemoryEventStore inner,
        StoreDefect defect,
        string realm,
        string area,
        ConcurrentDictionary<EventStreamAddress, byte> written,
        string? metadataMember) : IEventStore
    {
        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset = 0,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            if (defect == StoreDefect.ReturnsRecordsForAbsentStream)
            {
                yield return new DomainEventRecord(stream,
                    DomainEventSeed.Attach(new ConformanceEvent(1), Uuid.CreateVersion4(), 1), 0, new EventCursor("1"));
            }

            var records = new List<DomainEventRecord>();

            await foreach (var record in inner.ReadAsync(stream,
                               defect == StoreDefect.IgnoresFromOffset ? 0 : fromOffset, ct))
            {
                records.Add(record);
            }

            if (defect == StoreDefect.DropsAppendedRecords && records.Count > 0)
            {
                records.RemoveAt(records.Count - 1);
            }

            if (defect == StoreDefect.ReordersRecords)
            {
                // Keep the offsets ascending and swap only the events, so the suite is forced to judge
                // append order rather than tripping the offset check first.
                var events = records.Select(record => record.Event).Reverse().ToArray();
                records = [.. records.Select((record, index) => record with { Event = events[index] })];
            }

            foreach (var record in records)
            {
                yield return defect switch
                {
                    StoreDefect.ShiftsResourceOffsets => record with { ResourceOffset = record.ResourceOffset + 1 },
                    StoreDefect.ReportsForeignStream => record with
                    {
                        Stream = new EventStreamAddress(realm, area, "elsewhere")
                    },
                    _ => Corrupt(record, defect == StoreDefect.CorruptsOffsetPayload && fromOffset != 0)
                };
            }
        }

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            var records = new List<DomainEventRecord>();
            var read = defect == StoreDefect.PatternReadIgnoresArea
                ? EventStreamPattern.ForPattern(pattern.Realm)
                : pattern;

            try
            {
                await foreach (var record in inner.ReadAsync(read, cursor, ct))
                    records.Add(record);
            }
            catch (InvalidEventCursorException) when (defect == StoreDefect.PatternReadRestartsUnreadableCursor)
            {
                await foreach (var record in inner.ReadAsync(read, EventCursor.Start, ct))
                    records.Add(record);
            }
            catch (InvalidEventCursorException) when (defect == StoreDefect.PatternReadThrowsGenericCursorFailure)
            {
                throw new ArgumentException("The cursor is invalid.", nameof(cursor));
            }


            if (defect == StoreDefect.PatternReadIgnoresRealm)
            {
                // Adds same-area streams from every other realm, as a store keyed without the realm would.
                foreach (var stream in written.Keys.Where(stream =>
                             stream.Realm != pattern.Realm && stream.Area == pattern.Area))
                {
                    await foreach (var record in inner.ReadAsync(stream, 0, ct))
                        records.Add(record);
                }
            }

            if (defect == StoreDefect.PatternReadMissesStreams)
            {
                records.RemoveAll(record => record.Stream.Resource != "ordered");
            }

            if (defect == StoreDefect.PatternReadIsUnordered)
            {
                records.Reverse();
            }

            if (defect == StoreDefect.PatternReadGroupsByStream)
            {
                // Keeps each record's own cursor, as a store reading stream by stream would.
                records = [.. records.GroupBy(record => record.Stream).SelectMany(group => group)];
            }

            if (defect == StoreDefect.PatternReadRepeatsFirstCursor && records.Count > 1)
            {
                var repeated = records[0].NextCursor;
                records = [records[0], .. records.Skip(1).Select(record => record with { NextCursor = repeated })];
            }

            if (defect == StoreDefect.PatternReadResumesWithForeignIdentity && cursor != EventCursor.Start)
            {
                records =
                [
                    .. records.Select(record => record with
                    {
                        Event = DomainEventSeed.Attach(new ConformanceEvent(((ConformanceEvent)record.Event).Sequence),
                            record.Event.Metadata.AggregateId, record.Event.Metadata.AggregateVersion)
                    })
                ];
            }

            foreach (var record in records)
            {
                yield return defect == StoreDefect.PatternReadOmitsAreaOffset
                    ? record with { NextCursor = EventCursor.Start }
                    : Corrupt(record, defect == StoreDefect.CorruptsPatternPayload ||
                                      defect == StoreDefect.CorruptsCursorPayload && cursor != EventCursor.Start);
            }
        }

        DomainEventRecord Corrupt(DomainEventRecord record, bool corruptPayload)
        {
            if (!corruptPayload && defect is not (StoreDefect.CorruptsPayload or StoreDefect.SubstitutesType
                    or StoreDefect.RewritesMetadata))
            {
                return record;
            }

            DomainEvent replacement = defect == StoreDefect.SubstitutesType
                ? new ValueChanged(0)
                : new ConformanceEvent(defect == StoreDefect.RewritesMetadata
                    ? ((ConformanceEvent)record.Event).Sequence
                    : 0);
            replacement.AttachMetadata(defect == StoreDefect.RewritesMetadata
                ? metadataMember switch
                {
                    "OccurredOnOffset" => record.Event.Metadata with
                    {
                        OccurredOn = record.Event.Metadata.OccurredOn.ToOffset(TimeSpan.FromHours(1))
                    },
                    "EventId" => record.Event.Metadata with { EventId = Uuid.CreateVersion4() },
                    "AggregateId" => record.Event.Metadata with { AggregateId = Uuid.CreateVersion4() },
                    "AggregateVersion" => record.Event.Metadata with { AggregateVersion = 99 },
                    "CorrelationId" => record.Event.Metadata with { CorrelationId = Uuid.CreateVersion4() },
                    "CausationId" => record.Event.Metadata with { CausationId = Uuid.CreateVersion4() },
                    "ExecutionId" => record.Event.Metadata with { ExecutionId = Uuid.CreateVersion4() },
                    "Actor" => record.Event.Metadata with
                    {
                        Actor = new ActorAttribution("rewritten", "conformance-issuer")
                    },
                    "IsAudit" => record.Event.Metadata with { IsAudit = !record.Event.Metadata.IsAudit },
                    _ => record.Event.Metadata with { OccurredOn = DateTimeOffset.UnixEpoch }
                }
                : record.Event.Metadata);
            return record with { Event = replacement };
        }

        public async ValueTask AppendAsync(
            EventStreamAddress stream,
            ulong expectedStreamPosition,
            IReadOnlyList<DomainEvent> events,
            CancellationToken ct = default
        )
        {
            _ = written.TryAdd(stream, 0);

            if (defect == StoreDefect.AcceptsAppendAheadOfStream)
            {
                var actual = 0UL;

                await foreach (var _ in inner.ReadAsync(stream, 0, ct))
                    actual++;

                await inner.AppendAsync(stream, Math.Min(expectedStreamPosition, actual), events, ct);
                return;
            }


            if (defect == StoreDefect.LosesConcurrentAppendRace)
            {
                var observed = 0UL;

                await foreach (var _ in inner.ReadAsync(stream, 0, ct))
                    observed++;


                if (observed != expectedStreamPosition)
                    throw new EventStreamConcurrencyException("stale append");

                await Task.Delay(50, ct);
                // Appends at whatever the end is by now, retrying past other racers, as a store that never
                // re-checks would.
                while (true)
                {
                    var actual = 0UL;

                    await foreach (var _ in inner.ReadAsync(stream, 0, ct))
                        actual++;

                    try
                    {
                        await inner.AppendAsync(stream, actual, events, ct);
                        return;
                    }
                    catch (EventStreamConcurrencyException)
                    {
                    }
                }
            }

            if (defect == StoreDefect.AcceptsStaleAppend)
            {
                var actual = 0UL;

                await foreach (var _ in inner.ReadAsync(stream, 0, ct))
                    actual++;

                await inner.AppendAsync(stream, actual, events, ct);
                return;
            }

            try
            {
                await inner.AppendAsync(stream, expectedStreamPosition, events, ct);
            }
            catch (EventStreamConcurrencyException) when (defect == StoreDefect.ThrowsAdapterExceptionOnConflict)
            {
                throw new InvalidOperationException("stale append");
            }
            catch (EventStreamConcurrencyException) when (defect == StoreDefect.WritesDespiteConflict)
            {
                var actual = 0UL;

                await foreach (var _ in inner.ReadAsync(stream, 0, ct))
                    actual++;

                await inner.AppendAsync(stream, actual, events, ct);
                throw;
            }
        }
    }

    sealed class DefectiveDeduplicationProbe(DeduplicationDefect defect) : IReactionDeduplicationProbe
    {
        readonly ConcurrentDictionary<Uuid, byte> _durable = new();
        int _concurrentReaderCount;

        TaskCompletionSource _concurrentReaders =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        Uuid? _sequentialEventId;
        ConcurrentDictionary<Uuid, byte> _session = new();

        public ValueTask ResetAsync(CancellationToken ct = default)
        {
            _durable.Clear();
            _session = new ConcurrentDictionary<Uuid, byte>();
            _sequentialEventId = null;
            _concurrentReaderCount = 0;
            _concurrentReaders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return ValueTask.CompletedTask;
        }

        public ValueTask ReopenAsync(CancellationToken ct = default)
        {
            // A guard whose bookkeeping is only in memory forgets everything a restart discards.
            _session = new ConcurrentDictionary<Uuid, byte>();
            return ValueTask.CompletedTask;
        }

        public async ValueTask<bool> ExecuteAsync(
            Uuid eventId,
            Func<CancellationToken, ValueTask> effect,
            CancellationToken ct = default
        )
        {
            if (defect == DeduplicationDefect.ReportsFirstAsDuplicate)
            {
                return false;
            }

            var seen = defect == DeduplicationDefect.ForgetsAfterReopen ? _session : _durable;
            bool first;

            if (defect == DeduplicationDefect.LosesConcurrentRace)
            {
                _sequentialEventId ??= eventId;
                var already = seen.ContainsKey(eventId);

                if (eventId != _sequentialEventId)
                {
                    // Hold the first two concurrent readers until both have observed the empty slot.
                    // This injects the check-then-act defect deterministically even on a saturated runner.
                    if (Interlocked.Increment(ref _concurrentReaderCount) == 2)
                        _concurrentReaders.TrySetResult();

                    await _concurrentReaders.Task.WaitAsync(ct);
                }


                first = !already;
                seen[eventId] = 0;
            }
            else if (defect == DeduplicationDefect.LosesSynchronousRace)
            {
                _sequentialEventId ??= eventId;
                var already = seen.ContainsKey(eventId);

                if (eventId != _sequentialEventId)
                {
                    // Blocks instead of yielding: callers started one after another never overlap, so only an
                    // attempt that already runs on its own thread meets a second one here.
                    if (Interlocked.Increment(ref _concurrentReaderCount) == 2)
                        _concurrentReaders.TrySetResult();

                    _ = _concurrentReaders.Task.Wait(TimeSpan.FromSeconds(1), ct);
                }


                first = !already;
                seen[eventId] = 0;
            }
            else
            {
                first = defect == DeduplicationDefect.ExecutesSequentialDuplicate || seen.TryAdd(eventId, 0);
            }


            if (!first)
            {
                return false;
            }

            await effect(ct);
            return true;
        }
    }

    sealed class MismatchedIdentityProbe(string? rebuildId, string component) : IProjectionStoreConformanceProbe
    {
        public CheckpointIdentity LiveIdentity { get; } = new(
            "conformance", EventStreamPattern.ForPattern("testing", "projection"));

        public CheckpointIdentity RebuildIdentity { get; } = new(
            component, EventStreamPattern.ForPattern("testing", "projection"), rebuildId);

        public ValueTask ResetAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask<IProjectionStoreConformanceSession> OpenSessionAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("The suite must reject the identities before opening a session.");
    }

    sealed class ShapedProjectionProbe(ProjectionStoreShape shape, int staleOpenDelayMilliseconds = 0)
        : IProjectionStoreConformanceProbe, IDisposable
    {
        readonly Lock _gate = new();
        readonly Dictionary<CheckpointIdentity, (string? Value, ProjectionCheckpoint Checkpoint)> _states = [];
        readonly SemaphoreSlim _writer = new(1, 1);
        volatile bool _winnerStaged;
        TaskCompletionSource _overlappingBatchOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        ProjectionStoreShape Shape => shape;
        TimeSpan StaleOpenDelay => TimeSpan.FromMilliseconds(staleOpenDelayMilliseconds);

        public void Dispose() => _writer.Dispose();

        public CheckpointIdentity LiveIdentity { get; } = new(
            "conformance", EventStreamPattern.ForPattern("testing", "projection"));

        public CheckpointIdentity RebuildIdentity { get; } = new(
            "conformance", EventStreamPattern.ForPattern("testing", "projection"), "rebuild-1");

        public ValueTask ResetAsync(CancellationToken ct = default)
        {
            lock (_gate)
                _states.Clear();
            _winnerStaged = false;
            _overlappingBatchOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return ValueTask.CompletedTask;
        }

        public ValueTask<IProjectionStoreConformanceSession> OpenSessionAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IProjectionStoreConformanceSession>(new Session(this));

        ProjectionCheckpoint CheckpointOf(CheckpointIdentity identity)
        {
            lock (_gate)
                return _states.GetValueOrDefault(Key(identity)).Checkpoint;
        }

        CheckpointIdentity Key(CheckpointIdentity identity) => Shape switch
        {
            ProjectionStoreShape.KeysByComponentAndGeneration => new CheckpointIdentity(identity.ComponentName,
                EventStreamPattern.ForPattern("any"), identity.RebuildId),
            ProjectionStoreShape.KeysWithoutResource => new CheckpointIdentity(identity.ComponentName,
                EventStreamPattern.ForPattern(identity.Pattern.Realm, identity.Pattern.Area), identity.RebuildId),
            _ => identity
        };

        sealed class Session(ShapedProjectionProbe probe) : IProjectionStoreConformanceSession, IProjectionStore
        {
            readonly ShapedProjectionProbe _probe = probe;
            Batch? _batch;

            public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
                CheckpointIdentity identity,
                CancellationToken ct = default
            ) =>
                ValueTask.FromResult(_probe.CheckpointOf(identity));

            public async ValueTask<IProjectionBatch> BeginAsync(
                ProjectionBatchContext context,
                CancellationToken ct = default
            )
            {
                var overlapping = _probe.Shape == ProjectionStoreShape.ChecksCheckpointOnlyAtBegin &&
                                  _probe._winnerStaged;

                if (overlapping)
                    await Task.Delay(_probe.StaleOpenDelay, ct);

                var locked = false;

                if (_probe.Shape == ProjectionStoreShape.LocksAtBegin)
                {
                    await _probe._writer.WaitAsync(ct);
                    locked = true;
                }


                if (_probe.Shape != ProjectionStoreShape.DiscardsWinner
                    && _probe.CheckpointOf(context.Identity) != context.Checkpoint)
                {
                    if (locked)
                        _ = _probe._writer.Release();

                    throw new ProjectionConcurrencyException("stale checkpoint");
                }

                _batch = new Batch(this, context, locked, new StrongBox<string?>());

                if (overlapping)
                {
                    _probe._winnerStaged = false;
                    _ = _probe._overlappingBatchOpened.TrySetResult();
                }


                return _batch;
            }

            public IProjectionStore Store => this;

            public ValueTask StageValueAsync(ProjectionWriteBatch batch, string value, CancellationToken ct = default)
            {
                batch.GetState<StrongBox<string?>>(this).Value = value;

                if (_probe.Shape == ProjectionStoreShape.ChecksCheckpointOnlyAtBegin && value == "winner")
                    _probe._winnerStaged = true;

                return ValueTask.CompletedTask;
            }

            public ValueTask<string?> ReadValueAsync(CheckpointIdentity identity, CancellationToken ct = default)
            {
                lock (_probe._gate)
                    return ValueTask.FromResult(_probe._states.GetValueOrDefault(_probe.Key(identity)).Value);
            }

            public ValueTask FailNextCommitAsync(CancellationToken ct = default)
            {
                _batch!.FailNext = true;
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            sealed class Batch(Session session, ProjectionBatchContext context, bool locked, StrongBox<string?> staged) : IProjectionBatch
            {
                bool _locked = locked;

                public ProjectionWriteBatch Writes { get; } = new(context.Identity, session, staged);

                string? Value => staged.Value;

                public bool FailNext { get; set; }

                public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
                {
                    Writes.Close(session);
                    // Like a database transaction, a locking batch ends at commit whether or not it succeeds.
                    try
                    {
                        // Inject the defective overlap explicitly: a delayed or unscheduled stale
                        // opener must still observe the pre-commit checkpoint before the winner commits.
                        if (session._probe.Shape == ProjectionStoreShape.ChecksCheckpointOnlyAtBegin &&
                            Value == "winner")
                        {
                            await session._probe._overlappingBatchOpened.Task.WaitAsync(ct);
                        }

                        Commit(checkpoint);
                    }
                    finally
                    {
                        Unlock();
                    }
                }

                public ValueTask DisposeAsync()
                {
                    Writes.Close(session);
                    Unlock();
                    return ValueTask.CompletedTask;
                }

                void Commit(ProjectionCheckpoint checkpoint)
                {
                    if (FailNext)
                    {
                        FailNext = false;
                        throw new IOException("injected commit failure");
                    }

                    var probe = session._probe;
                    lock (probe._gate)
                    {
                        var key = probe.Key(context.Identity);
                        var current = probe._states.GetValueOrDefault(key);

                        if (probe.Shape != ProjectionStoreShape.ChecksCheckpointOnlyAtBegin
                            && current.Checkpoint != context.Checkpoint)
                        {
                            if (probe.Shape == ProjectionStoreShape.DiscardsWinner)
                            {
                                // Rejects the loser, then drops the winner's committed batch as well.
                                _ = probe._states.Remove(key);
                            }

                            throw new ProjectionConcurrencyException("stale checkpoint");
                        }


                        probe._states[key] = (Value, checkpoint);
                    }
                }

                void Unlock()
                {
                    if (_locked)
                    {
                        _locked = false;
                        _ = session._probe._writer.Release();
                    }
                }
            }
        }
    }
}
