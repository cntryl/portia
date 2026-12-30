using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cntryl.Portia;

/// <summary>Verifies bounded source-progress observations without replaying business payloads.</summary>
public sealed class FitzEventStoreProgressTests
{
    /// <summary>A large event catalog contributes one immutable clause for each distinct exclusion.</summary>
    [Fact]
    public void ShouldShareExclusionsGivenManyProcessorSelectionsAndCatalogVersions()
    {
        // Arrange
        const int exclusions = 1024;
        const int processors = 64;
        Type[] tags = [typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int),
            typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal)];
        var catalog = new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed")
            .Register<ValueAudited>(1, "test.value.audited");
        var register = typeof(DomainEventTypeCatalog).GetMethod(nameof(DomainEventTypeCatalog.Register))!;

        for (var index = 0; index < exclusions; index++)
        {
            var type = typeof(CatalogEvent<,,>).MakeGenericType(tags[index / 144], tags[index / 12 % 12], tags[index % 12]);
            _ = register.MakeGenericMethod(type).Invoke(catalog, [index + 1, "test.catalog.event"]);
        }

        var store = new FitzEventStore(new ProgressClient(new StreamReadBatch([], 0, 0, true)), TestJson.DomainSerializer(catalog));

        // Act
        var filters = Enumerable.Range(0, processors).Select(index => store.CreateProcessorFilter(
            [index % 2 == 0 ? typeof(ValueChanged) : typeof(ValueAudited)])!).ToArray();
        var uniqueClauses = filters.SelectMany(filter => filter.Clauses).Distinct(ReferenceEqualityComparer.Instance).Count();

        // Assert
        Assert.All(filters, filter => Assert.Equal(exclusions + 1, filter.Clauses.Count));
        Assert.Equal(exclusions + 2, uniqueClauses);
        Assert.Same(filters[0].Clauses[^1].Value, filters[1].Clauses[^1].Value);
    }

    sealed record CatalogEvent<TFirst, TSecond, TThird> : DomainEvent;

    /// <summary>Fitz must apply a byte budget before returning either kind of replay page.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldBoundReplayBytesGivenFilteredOrFullRead(bool filtered)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new ProgressClient(new StreamReadBatch([], 0, 0, true));
        var catalog = new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed")
            .Register<ValueAudited>(1, "test.value.audited");
        var store = new FitzEventStore(client, TestJson.DomainSerializer(catalog));
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");

        // Act
        if (filtered)
            await store.ReadProcessorPageAsync(pattern, EventCursor.Start, [typeof(ValueChanged)], 512, ct);
        else
            _ = await store.ReadAsync(pattern, ct: ct).ToListAsync(ct);

        // Assert
        Assert.Equal(256UL * 1024, Assert.Single(client.ByteBudgets));
    }

    /// <summary>Pages share a filter while the catalog and handler selection still describe the same events.</summary>
    [Fact]
    public async Task ShouldReuseFilterGivenRepeatedReadsAndRefreshGivenChangedSelection()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var catalog = new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")
            .Register<ValueAudited>(1, "test.value.audited");
        var client = new ProgressClient(new StreamReadBatch([], 0, 0, true));
        var store = new FitzEventStore(client, TestJson.DomainSerializer(catalog));
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        Type[] types = [typeof(ValueChanged)];

        // Act
        await store.ReadProcessorPageAsync(pattern, EventCursor.Start, types, 8, ct);
        await store.ReadProcessorPageAsync(pattern, EventCursor.Start, types, 8, ct);
        types[0] = typeof(ValueAudited);
        await store.ReadProcessorPageAsync(pattern, EventCursor.Start, types, 8, ct);
        catalog.Register<WidgetNamed>(1, "test.widget.named");
        await store.ReadProcessorPageAsync(pattern, EventCursor.Start, types, 8, ct);

        // Assert
        Assert.Equal(4, client.Filters.Count);
        Assert.Same(client.Filters[0], client.Filters[1]);
        Assert.Equal("1:test.value.audited", Assert.Single(client.Filters[0]!.Clauses).Value);
        Assert.Equal("1:test.value.changed", Assert.Single(client.Filters[2]!.Clauses).Value);
        Assert.Equal(2, client.Filters[3]!.Clauses.Count);
        Assert.Contains(client.Filters[3]!.Clauses, clause => clause.Value == "1:test.widget.named");
    }

    /// <summary>The retained record count can be zero while a rebuild still has required source positions.</summary>
    [Theory]
    [InlineData(0UL)]
    [InlineData(7UL)]
    public async Task ShouldUseAllocatedSourceEndGivenNoRetainedRecords(ulong head)
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var metadata = new StreamMetadata(0, 0, 0) { Scope = StreamMetadataScope.Area, NextOffset = head };
        var client = new ProgressClient(Page(true), metadata);
        IProjectionRebuildSource source = Store(client);

        // Act
        var target = await source.CaptureRebuildTargetAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(head == 0 ? EventCursor.Start : Cursor(pattern, head), target);
        Assert.Equal(pattern.ToString(), Assert.Single(client.MetadataRoutes));
        Assert.Empty(client.Reads);
    }

    /// <summary>Metadata without a durable source end cannot qualify an empty rebuild.</summary>
    [Fact]
    public async Task ShouldRejectRebuildGivenBrokerWithoutPatternMetadata()
    {
        // Arrange
        var client = new ProgressClient(Page(true));
        IProjectionRebuildSource source = Store(client);

        // Act
        var error = await Record.ExceptionAsync(() => source.CaptureRebuildTargetAsync(
            EventStreamPattern.ForPattern("tenant", "orders"), TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.IsType<NotSupportedException>(error);
        Assert.Empty(client.Reads);
    }

    /// <summary>A source evidence check requests one physical record, even when more records follow.</summary>
    [Fact]
    public async Task ShouldRequestOneRecordGivenSourceEvidenceLookup()
    {
        // Arrange
        var stream = new EventStreamAddress("tenant", "orders", "one");
        var client = new ProgressClient(Page(true, Item(12, 20, 25)));
        var ev = DomainEventSeed.Attach(new UserCreated(Uuid.CreateVersion4()), Uuid.CreateVersion4(), 13);
        IDomainEventReader store = new FitzEventStore(client, new FixedEventSerializer(ev));

        // Act
        var record = await store.ReadRecordAsync(stream, 12, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal((stream.ToString(), 12UL, 1UL), Assert.Single(client.Reads));
        Assert.Same(ev, record?.Event);
    }

    /// <summary>Fitz orders bound cursors by their positions rather than their text.</summary>
    [Fact]
    public void ShouldComparePositionsGivenBoundCursors()
    {
        // Arrange
        var store = Store(new ProgressClient(Page(false)));
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");

        // Act
        var ordering = ((IDomainEventCursorComparer)store).Compare(pattern, Cursor(pattern, 9), Cursor(pattern, 10));

        // Assert
        Assert.True(ordering < 0);
    }

    /// <summary>Cursor ordering rejects a cursor issued for a different source.</summary>
    [Fact]
    public void ShouldRejectCursorGivenDifferentPatternForComparison()
    {
        // Arrange
        var store = Store(new ProgressClient(Page(false)));
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var other = Cursor(EventStreamPattern.ForPattern("tenant", "accounts"), 1);

        // Act
        var error = Record.Exception(() => ((IDomainEventCursorComparer)store).Compare(pattern, other, EventCursor.Start));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
    }

    /// <summary>Pattern reads reject malformed cursors before they return the async sequence.</summary>
    [Fact]
    public void ShouldExposeTypedCursorRejectionBeforeEnumerationGivenMalformedCursor()
    {
        // Arrange
        var client = new ProgressClient(Page(false));
        var store = Store(client);
        var pattern = EventStreamPattern.ForPattern("tenant");

        // Act
        var error = Record.Exception(() => store.ReadAsync(
            pattern,
            new EventCursor("not-a-portia-cursor"),
            TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal("Cntryl.Portia.InvalidEventCursorException", error?.GetType().FullName);
        Assert.Empty(client.Reads);
    }

    /// <summary>A cursor issued for another route or by another reader is rejected before Fitz is called.</summary>
    [Theory]
    [InlineData("another pattern")]
    [InlineData("another reader")]
    [InlineData("unbound offset")]
    public void ShouldRejectBeforeCallingFitzGivenCursorNotIssuedForPattern(string origin)
    {
        // Arrange
        var client = new ProgressClient(Page(false));
        var store = Store(client);
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var cursor = origin switch
        {
            "another pattern" => Cursor(EventStreamPattern.ForPattern("tenant", "accounts"), 1),
            "another reader" => new Testing.InMemoryEventStore().CursorAt(pattern, 1),
            _ => new EventCursor("1")
        };

        // Act
        var error = Record.Exception(() => store.ReadAsync(pattern, cursor, TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
        Assert.Empty(client.Reads);
        Assert.Empty(client.MetadataRoutes);
    }

    /// <summary>Progress observations reject a cursor issued for another route before Fitz is called.</summary>
    [Fact]
    public async Task ShouldRejectProgressBeforeCallingFitzGivenCursorForAnotherPattern()
    {
        // Arrange
        var client = new ProgressClient(Page(false));
        var store = Store(client);
        var cursor = Cursor(EventStreamPattern.ForPattern("tenant", "accounts"), 1);

        // Act
        var error = await Record.ExceptionAsync(async () => await store.GetProgressAsync(
            EventStreamPattern.ForPattern("tenant", "orders"), cursor, TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
        Assert.Empty(client.Reads);
        Assert.Empty(client.MetadataRoutes);
    }

    /// <summary>A tenant template must be bound before a Fitz pattern read.</summary>
    [Fact]
    public void ShouldRejectUnboundPatternGivenFitzPatternRead()
    {
        // Arrange
        var client = new ProgressClient(Page(false));
        var store = Store(client);
        var pattern = EventStreamPattern.ForTenant("orders");

        // Act
        var error = Record.Exception(() => store.ReadAsync(
            pattern,
            EventCursor.Start,
            TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<ArgumentException>(error);
        Assert.Empty(client.Reads);
    }

    /// <summary>A resource tail uses the concrete stream watermark without a progress probe.</summary>
    [Fact]
    public async Task ShouldReturnResourceTailGivenResourceMetadata()
    {
        // Arrange
        var client = new ProgressClient(Page(false), new StreamMetadata(0, 2, 3));
        var store = Store(client);
        var pattern = EventStreamPattern.ForPattern("tenant", "orders", "one");

        // Act
        var tail = await store.GetTailCursorAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 3), tail);
        Assert.Equal(pattern.ToString(), Assert.Single(client.MetadataRoutes));
        Assert.Empty(client.Reads);
    }

    /// <summary>A pattern tail uses broker metadata without replaying retained events.</summary>
    [Fact]
    public async Task ShouldReturnPatternTailGivenPatternMetadata()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var metadata = new StreamMetadata(0, 0, 0)
        {
            Scope = StreamMetadataScope.Area,
            NextOffset = 1025,
            IsSupported = true
        };
        var client = new ProgressClient(Page(false), metadata);
        var store = Store(client);

        // Act
        var tail = await store.GetTailCursorAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 1025), tail);
        Assert.Equal(pattern.ToString(), Assert.Single(client.MetadataRoutes));
        Assert.Empty(client.Reads);
    }

    /// <summary>A realm tail scans bounded pages without deserializing event bodies.</summary>
    [Fact]
    public async Task ShouldReachRealmTailGivenMultipleReadPages()
    {
        // Arrange
        var firstItems = Enumerable.Range(0, 1024)
            .Select(offset => Item((ulong)offset, (ulong)offset, (ulong)offset))
            .ToArray();
        var pages = new[]
        {
            new StreamReadBatch(firstItems, 0, 1024, false),
            new StreamReadBatch([Item(1024, 1024, 1024)], 1024, 1025, true)
        };
        var client = new TailClient(pages);
        var store = Store(client);
        var pattern = EventStreamPattern.ForPattern("tenant");

        // Act
        var tail = await store.GetTailCursorAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 1025), tail);
        Assert.Equal(new ulong[] { 0, 1024 }, client.Reads);
    }

    /// <summary>A resource cursor older than the retained suffix is rejected as unreadable.</summary>
    [Fact]
    public async Task ShouldRejectCursorBeforeRetentionGivenResourcePatternRead()
    {
        // Arrange
        var client = new ProgressClient(Page(false), new StreamMetadata(3, 4, 2));
        var store = Store(client);
        var pattern = EventStreamPattern.ForPattern("tenant", "orders", "one");

        // Act
        var error = await Record.ExceptionAsync(async () =>
            await store.ReadAsync(pattern, Cursor(pattern, 2), TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
        Assert.Empty(client.Reads);
    }

    /// <summary>An area cursor whose position has expired from retained history is rejected as unreadable.</summary>
    [Fact]
    public async Task ShouldRejectCursorBeforeRetentionGivenAreaPatternRead()
    {
        // Arrange
        const string route = "stream://tenant/orders/one";
        var retained = new StreamRecord(route, 3, 3, 3, null, new byte[] { 255 },
            System.Text.Encoding.UTF8.GetBytes(route), 0);
        var client = new ProgressClient(Page(false, new StreamReadItem(route, StreamReadItemKind.Event, retained)));
        var store = Store(client);
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");

        // Act
        var error = await Record.ExceptionAsync(async () =>
            await store.ReadAsync(pattern, Cursor(pattern, 1), TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
    }

    /// <summary>A realm cursor beyond the current tail is rejected as unreadable.</summary>
    [Fact]
    public async Task ShouldRejectCursorBeyondTailGivenRealmPatternRead()
    {
        // Arrange
        var client = new ProgressClient(Page(false));
        var store = Store(client);
        var pattern = EventStreamPattern.ForPattern("tenant");

        // Act
        var error = await Record.ExceptionAsync(async () =>
            await store.ReadAsync(pattern, Cursor(pattern, 999), TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
    }

    /// <summary>A withheld source entry is a history failure, not cursor rejection.</summary>
    [Fact]
    public async Task ShouldReportWithheldHistoryGivenPatternRead()
    {
        // Arrange
        var withheld = new StreamReadItem("stream://tenant/orders/one", StreamReadItemKind.Filtered, Offset: 0);
        var client = new ProgressClient(Page(false, withheld));
        var store = Store(client);
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");

        // Act
        var error = await Record.ExceptionAsync(async () =>
            await store.ReadAsync(pattern, EventCursor.Start, TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(error);
        Assert.NotEqual(typeof(InvalidEventCursorException), error?.GetType());
    }

    /// <summary>Withheld entries that cannot prove contiguous server filtering never advance a page.</summary>
    [Theory]
    [InlineData(null, 0UL, "stream://tenant/orders/one")]
    [InlineData(StreamFilteredReason.Permission, 0UL, "stream://tenant/orders/one")]
    [InlineData(StreamFilteredReason.Projection, 0UL, "stream://tenant/orders/one")]
    [InlineData(StreamFilteredReason.ServerFilter, 1UL, "stream://tenant/orders/one")]
    [InlineData(StreamFilteredReason.ServerFilter, 0UL, "stream://tenant/other/one")]
    public async Task ShouldRejectUnprovenProgressGivenWithheldEvent(
        StreamFilteredReason? reason,
        ulong offset,
        string route
    )
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var item = new StreamReadItem(route, StreamReadItemKind.Filtered, Offset: offset, Reason: reason);
        var client = new ProgressClient(new StreamReadBatch([item], 0, offset + 1, true));
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed"));
        var store = new FitzEventStore(client, serializer);
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");

        // Act
        var error = await Record.ExceptionAsync(() =>
            store.ReadProcessorPageAsync(pattern, EventCursor.Start, [typeof(WidgetNamed)], 8, ct).AsTask());

        // Assert
        Assert.IsType<InvalidEventCursorException>(error);
        Assert.Single(client.Reads);
    }

    /// <summary>Generated JSON preserves opaque cursor values, start positions, and absent source positions.</summary>
    [Theory]
    [InlineData("7", "12")]
    [InlineData("opaque/processor:v1", "opaque/source:v2")]
    [InlineData(null, null)]
    [InlineData(null, "")]
    public void ShouldRoundTripProgressCursorsGivenGeneratedJson(string? position, string? sourcePosition)
    {
        // Arrange
        var expected = new EventStreamProgress(position is null ? EventCursor.Start : new EventCursor(position),
            sourcePosition is null ? null :
            sourcePosition.Length == 0 ? EventCursor.Start : new EventCursor(sourcePosition),
            5, false, new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero), 5);
        var json = JsonSerializer.Serialize(expected, EventStreamProgressJsonContext.Default.EventStreamProgress);

        // Act
        var actual = JsonSerializer.Deserialize(json, EventStreamProgressJsonContext.Default.EventStreamProgress);

        // Assert
        Assert.Equal(expected, actual);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(position ?? string.Empty, document.RootElement.GetProperty("position").GetString());

        if (sourcePosition is null)
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("source_position").ValueKind);
        else
            Assert.Equal(sourcePosition, document.RootElement.GetProperty("source_position").GetString());
    }

    /// <summary>Realm and area observations use their own offset coordinates.</summary>
    [Theory]
    [InlineData("orders", 10UL, 12UL)]
    [InlineData(null, 30UL, 32UL)]
    public async Task ShouldObservePatternScopeWithoutDeserializingEventsGivenPatternAreaAndPosition(
        string? area,
        ulong position,
        ulong head
    )
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", area);
        var client = new ProgressClient(Page(false, Item(3, 10, 30), Item(4, 11, 31)));
        var clock = new ManualTestClock();
        var store = new FitzEventStore(client, new UnusedSerializer(), logger: null, clock);

        // Act
        var progress = await store.GetProgressAsync(pattern, Cursor(pattern, position), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(clock.GetUtcNow(), progress.ObservedAt);
        Assert.Equal(Cursor(pattern, position), progress.Position);
        Assert.Equal(Cursor(pattern, head), progress.SourcePosition);
        Assert.Equal(2UL, progress.PendingEvents);
        Assert.Equal(progress.PendingEvents, progress.PendingEventsLowerBound);
        Assert.False(progress.IsCaughtUp);
        Assert.Equal((pattern.ToString(), position, 1024UL), Assert.Single(client.Reads));
        Assert.Equal(256UL * 1024, Assert.Single(client.ByteBudgets));
    }

    /// <summary>Pattern metadata supplies the source head while a bounded read verifies its backlog.</summary>
    [Fact]
    public async Task ShouldUseMetadataAndBoundedRecordsGivenPatternProgress()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var metadata = new StreamMetadata(0, 0, 0)
        {
            Scope = StreamMetadataScope.Area,
            NextOffset = 12,
            IsSupported = true
        };
        var client = new ProgressClient(Page(false, Item(3, 10, 30), Item(4, 11, 31)), metadata);

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, Cursor(pattern, 10),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 12), progress.SourcePosition);
        Assert.Equal(2UL, progress.PendingEvents);
        Assert.Equal(2UL, progress.PendingEventsLowerBound);
        Assert.False(progress.IsCaughtUp);
        Assert.Equal((pattern.ToString(), 10UL, 2UL), Assert.Single(client.Reads));
    }

    /// <summary>An unexhausted page proves a lower bound without inventing a total backlog or head.</summary>
    [Fact]
    public async Task ShouldPreserveUnknownHeadGivenUnexhaustedPatternPage()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var client = new ProgressClient(Page(true, Item(3, 10, 30), Item(4, 11, 31)));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, Cursor(pattern, 10), TestContext.Current.CancellationToken);

        // Assert
        Assert.Null(progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.Equal(2UL, progress.PendingEventsLowerBound);
        Assert.False(progress.IsCaughtUp);
        Assert.Single(client.Reads);
    }

    /// <summary>An empty read alone cannot validate a checkpoint ahead of the source.</summary>
    [Fact]
    public async Task ShouldPreserveUnknownStatusGivenEmptyPatternThatCannotValidateCheckpoint()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant");
        var client = new ProgressClient(EmptyPage(100), previousPage: EmptyPage(99));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, Cursor(pattern, 100), TestContext.Current.CancellationToken);

        // Assert
        Assert.Null(progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.Null(progress.PendingEventsLowerBound);
        Assert.Null(progress.IsCaughtUp);
    }

    /// <summary>A bounded preceding-position probe validates a caught-up checkpoint.</summary>
    [Fact]
    public async Task ShouldValidateCheckpointAgainstPrecedingRecordGivenEmptyPattern()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant");
        var client = new ProgressClient(EmptyPage(3), previousPage: Page(false, Item(2, 2, 2)));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, Cursor(pattern, 3), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 3), progress.SourcePosition);
        Assert.Equal(0UL, progress.PendingEvents);
        Assert.Equal(0UL, progress.PendingEventsLowerBound);
        Assert.True(progress.IsCaughtUp);
        Assert.Equal(2, client.Reads.Count);
        Assert.Equal(1UL, client.Reads[1].Limit);
        Assert.All(client.ByteBudgets, budget => Assert.Equal(256UL * 1024, budget));
    }

    /// <summary>Expiry skips source offsets without producing withheld-entry markers.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldPreserveSourceProgressGivenExpiredOffsetsPrecedingReadableRecords(bool resource)
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders", resource ? "one" : null);
        var client = new ProgressClient(Page(false, Item(2, 2, 2)), new StreamMetadata(0, 2, 3));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, EventCursor.Start, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 3), progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.Equal(1UL, progress.PendingEventsLowerBound);
        Assert.False(progress.IsCaughtUp);
    }

    /// <summary>An exhausted page can advance across expired history without returning an event.</summary>
    [Fact]
    public async Task ShouldNotInventZeroHeadGivenEmptyPageCursorAdvanced()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var client = new ProgressClient(EmptyPage(8));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, EventCursor.Start, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 9), progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.Equal(0UL, progress.PendingEventsLowerBound);
        Assert.False(progress.IsCaughtUp);
    }

    /// <summary>A later resource page cannot inflate the lower bound beyond its sampled metadata frontier.</summary>
    [Fact]
    public async Task ShouldExcludeConcurrentAppendsGivenAppendsBeyondSampledResourceHead()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders", "one");
        var client = new ProgressClient(Page(false, Item(1, 1, 1), Item(2, 2, 2)), new StreamMetadata(0, 1, 2));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, EventCursor.Start, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 2), progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.Equal(1UL, progress.PendingEventsLowerBound);
        Assert.False(progress.IsCaughtUp);
    }

    /// <summary>Offset gaps do not disable validation of later duplicate source positions.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectDuplicatePositionsGivenExpiredGap(bool hasMore)
    {
        // Arrange
        var client = new ProgressClient(Page(hasMore, Item(2, 2, 2), Item(2, 2, 2)));

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await Store(client).GetProgressAsync(EventStreamPattern.ForPattern("tenant", "orders"), EventCursor.Start, TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(exception);
    }

    /// <summary>A withheld entry does not bypass scope validation of later records.</summary>
    [Fact]
    public async Task ShouldRejectRecordsGivenRecordOutsidePatternAfterWithheldEntry()
    {
        // Arrange
        var withheld = new StreamReadItem("stream://tenant/orders/one", StreamReadItemKind.Filtered, Offset: 0);

        // Act
        var client = new ProgressClient(Page(false, withheld, Item(1, 1, 1, "stream://other/orders/one")));

        // Assert
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Store(client).GetProgressAsync(EventStreamPattern.ForPattern("tenant", "orders"), EventCursor.Start, TestContext.Current.CancellationToken));
    }

    /// <summary>Withheld positions do not become a fabricated readable-event count.</summary>
    [Fact]
    public async Task ShouldNotCountUnreadEventsGivenWithheldEntries()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var withheld = new StreamReadItem("stream://tenant/orders/one", StreamReadItemKind.Filtered, Offset: 10);
        var client = new ProgressClient(Page(false, withheld, Item(4, 11, 31)));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, Cursor(pattern, 10), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 12), progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.Equal(1UL, progress.PendingEventsLowerBound);
        Assert.False(progress.IsCaughtUp);
    }

    /// <summary>A resource's metadata supplies its head; a bounded read verifies its readable backlog.</summary>
    [Fact]
    public async Task ShouldUseMetadataAndBoundedRecordsGivenResourceProgress()
    {
        // Arrange
        var client = new ProgressClient(Page(false, Item(2, 10, 30), Item(3, 11, 31), Item(4, 12, 32)),
            new StreamMetadata(0, 4, 5));
        var pattern = EventStreamPattern.ForPattern("tenant", "orders", "one");

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, Cursor(pattern, 2), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 5), progress.SourcePosition);
        Assert.Equal(3UL, progress.PendingEvents);
        Assert.Equal(3UL, progress.PendingEventsLowerBound);
        Assert.False(progress.IsCaughtUp);
        Assert.Equal(pattern.ToString(), Assert.Single(client.MetadataRoutes));
        Assert.Equal((pattern.ToString(), 2UL, 3UL), Assert.Single(client.Reads));
        Assert.Equal(256UL * 1024, Assert.Single(client.ByteBudgets));
    }

    /// <summary>A large resource backlog remains bounded while preserving its known head.</summary>
    [Fact]
    public async Task ShouldKeepResourceHeadGivenBacklogExceedingProbe()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders", "one");
        var client = new ProgressClient(Page(true, Item(0, 0, 0), Item(1, 1, 1)), new StreamMetadata(0, 9999, 10000));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, Cursor(pattern, 0), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 10000), progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.Equal(2UL, progress.PendingEventsLowerBound);
        Assert.Equal(1024UL, Assert.Single(client.Reads).Limit);
    }

    /// <summary>A source behind the supplied checkpoint must not be called caught up.</summary>
    [Fact]
    public async Task ShouldPreserveUnknownStatusGivenResourceCheckpointBeyondSource()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders", "one");
        var client = new ProgressClient(Page(false), new StreamMetadata(0, 2, 3));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, Cursor(pattern, 5), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 3), progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.Null(progress.IsCaughtUp);
        Assert.Empty(client.Reads);
    }

    /// <summary>Retained suffixes cannot claim an exact count across missing source history.</summary>
    [Fact]
    public async Task ShouldPreserveUnknownCountGivenRetentionPastCheckpoint()
    {
        // Arrange
        var pattern = EventStreamPattern.ForPattern("tenant", "orders", "one");
        var client = new ProgressClient(Page(false), new StreamMetadata(3, 4, 2));

        // Act
        var progress = await Store(client).GetProgressAsync(pattern, Cursor(pattern, 1), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(Cursor(pattern, 5), progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.False(progress.IsCaughtUp);
        Assert.Empty(client.Reads);
    }

    /// <summary>Scope and cursor validation precede transport access.</summary>
    [Fact]
    public async Task ShouldRejectBeforeCallingFitzGivenUnboundPatternsAndForeignCursors()
    {
        // Arrange
        var client = new ProgressClient(Page(false));

        // Act
        var store = Store(client);

        // Assert
        _ = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await store.GetProgressAsync(EventStreamPattern.ForTenant("orders"), EventCursor.Start, TestContext.Current.CancellationToken));
        _ = await Assert.ThrowsAsync<InvalidEventCursorException>(async () =>
            await store.GetProgressAsync(EventStreamPattern.ForPattern("tenant"), new EventCursor("other-reader"), TestContext.Current.CancellationToken));
        Assert.Empty(client.Reads);
        Assert.Empty(client.MetadataRoutes);
    }

    /// <summary>Caller cancellation is preserved and never invokes the transport.</summary>
    [Fact]
    public async Task ShouldRespectCancellationGivenCanceledTokenBeforeObservingSource()
    {
        // Arrange
        var client = new ProgressClient(Page(false));
        using var cancellation = new CancellationTokenSource();

        // Act
        cancellation.Cancel();

        // Assert
        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await Store(client).GetProgressAsync(EventStreamPattern.ForPattern("tenant"), EventCursor.Start,
                cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Empty(client.Reads);
    }

    /// <summary>Even a lower-bound probe must not include records from another tenant or source pattern.</summary>
    [Fact]
    public async Task ShouldRejectRecordsGivenRecordOutsideObservedPattern()
    {
        // Arrange
        var client = new ProgressClient(Page(true, Item(0, 0, 0, "stream://other/orders/one")));

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await Store(client).GetProgressAsync(EventStreamPattern.ForPattern("tenant"), EventCursor.Start, TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(exception);
    }

    static FitzEventStore Store(IStreamClient client) => new(client, new UnusedSerializer());

    static EventCursor Cursor(EventStreamPattern pattern, ulong position) =>
        FitzEventCursor.Encode(pattern.ToString(), position);

    static StreamReadItem Item(ulong resource, ulong area, ulong realm, string route = "stream://tenant/orders/one")
    {
        var record = new StreamRecord(route, resource, area, realm, null, new byte[] { 255 }, null, 0);
        return new StreamReadItem(route, StreamReadItemKind.Event, record);
    }

    static StreamReadBatch Page(bool hasMore, params StreamReadItem[] items)
    {
        var last = items.LastOrDefault()?.Record;
        return new StreamReadBatch(items, 0, (last?.AreaOffset ?? 0) + 1, !hasMore);
    }

    static StreamReadBatch EmptyPage(ulong coveredOffset) => new([], 0, coveredOffset + 1, true);

    sealed class UnusedSerializer : IDomainEventSerializer
    {
        public ReadOnlyMemory<byte> Serialize(DomainEvent ev) =>
            throw new InvalidOperationException("A progress probe must not serialize events.");

        public DomainEvent Deserialize(ReadOnlyMemory<byte> data) =>
            throw new InvalidOperationException("A progress probe must not deserialize events.");
    }

    sealed class FixedEventSerializer(DomainEvent ev) : IDomainEventSerializer
    {
        public ReadOnlyMemory<byte> Serialize(DomainEvent value) => throw new NotSupportedException();

        public DomainEvent Deserialize(ReadOnlyMemory<byte> data) => ev;
    }

    sealed class ProgressClient(
        StreamReadBatch page,
        StreamMetadata? metadata = null,
        StreamReadBatch? previousPage = null) : IStreamClient
    {
        public List<(string Route, ulong Offset, ulong Limit)> Reads { get; } = [];
        public List<string> MetadataRoutes { get; } = [];
        public List<ulong?> ByteBudgets { get; } = [];
        public List<StreamFilterSet?> Filters { get; } = [];

        public IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            Reads.Add((route, startOffset, options!.BatchSize));
            ByteBudgets.Add(options.MaxBytes);
            Filters.Add(options.Filter);
            var batch = Reads.Count > 1 ? previousPage ?? page : page;
            var result = batch.Items.Count == 0 && batch.NextOffset == startOffset + 1
                ? new StreamReadBatch([], startOffset, startOffset, batch.CaughtUp)
                : batch;

            if (route.EndsWith("/*/*", StringComparison.Ordinal) && batch.Items.Count > 0 && batch.Items[^1].Record?.RealmOffset is { } realm)
                result = new StreamReadBatch(batch.Items, startOffset, realm + 1, batch.CaughtUp);

            return new[] { result }.ToAsyncEnumerable();
        }

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            MetadataRoutes.Add(route);
            return Task.FromResult(metadata ?? new StreamMetadata(0, 0, 0)
            {
                Scope = StreamMetadataScope.Unknown,
                IsSupported = false
            });
        }

        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    sealed class TailClient(StreamReadBatch[] pages) : IStreamClient
    {
        public List<ulong> Reads { get; } = [];

        public IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            Reads.Add(startOffset);
            var page = pages[Reads.Count - 1];
            return new[] { page }.ToAsyncEnumerable();
        }

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            Task.FromResult(new StreamMetadata(0, 0, 0)
            {
                Scope = StreamMetadataScope.Unknown,
                IsSupported = false
            });

        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(EventStreamProgress))]
sealed partial class EventStreamProgressJsonContext : JsonSerializerContext
{
}
