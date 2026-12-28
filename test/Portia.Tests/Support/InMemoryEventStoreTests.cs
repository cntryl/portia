namespace Cntryl.Portia;

/// <summary>
///     Verifies the in-memory event-store contract.
/// </summary>
public sealed class InMemoryEventStoreTests
{
    /// <summary>Pattern reads expose cursor rejection with a dedicated exception type.</summary>
    [Fact]
    public void ShouldExposeTypedCursorRejectionGivenMalformedPatternCursor()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("test");

        // Act
        var error = Record.Exception(() => store.ReadAsync(
            pattern,
            new EventCursor("not-a-portia-cursor"),
            TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal("Cntryl.Portia.InvalidEventCursorException", error?.GetType().FullName);
    }

    /// <summary>A tenant template must be bound before an in-memory pattern read.</summary>
    [Fact]
    public void ShouldRejectUnboundPatternGivenInMemoryPatternRead()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForTenant("orders");

        // Act
        var error = Record.Exception(() => store.ReadAsync(
            pattern,
            EventCursor.Start,
            TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<ArgumentException>(error);
    }

    /// <summary>A future position beyond the known pattern tail is rejected as an invalid cursor.</summary>
    [Fact]
    public void ShouldRejectGivenWellFormedCursorBeyondPatternTail()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("test");

        // Act
        var error = Record.Exception(() => store.ReadAsync(
            pattern,
            store.CursorAt(pattern, 999),
            TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
    }

    /// <summary>A cursor is readable only by the store instance and pattern that issued it.</summary>
    [Theory]
    [InlineData("another store")]
    [InlineData("another pattern")]
    [InlineData("unbound offset")]
    public void ShouldRejectGivenCursorNotIssuedForThisStoreAndPattern(string origin)
    {
        // Arrange
        var store = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("test", "orders");
        var cursor = origin switch
        {
            "another store" => new InMemoryEventStore().CursorAt(pattern, 0),
            "another pattern" => store.CursorAt(EventStreamPattern.ForPattern("test", "customers"), 0),
            _ => new EventCursor("0")
        };

        // Act
        var error = Record.Exception(() => store.ReadAsync(pattern, cursor, TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
    }

    /// <summary>The reader contract exposes a direct tail-cursor operation.</summary>
    [Fact]
    public void ShouldExposeTailCursorOnReaderContractGivenEventStreamReader()
    {
        // Arrange
        var method = typeof(IDomainEventReader).GetMethod("GetTailCursorAsync");

        // Act
        var returnType = method?.ReturnType;

        // Assert
        Assert.Equal(typeof(System.Threading.Tasks.ValueTask<EventCursor>), returnType);
    }

    /// <summary>An empty in-memory pattern starts at the tail cursor.</summary>
    [Fact]
    public async Task ShouldReturnStartGivenEmptyPatternTail()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("test");

        // Act
        var tail = await store.GetTailCursorAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(EventCursor.Start, tail);
    }

    /// <summary>A realm tail follows all committed events across its areas.</summary>
    [Fact]
    public async Task ShouldReturnRealmTailGivenEventsInMultipleStreams()
    {
        // Arrange
        var firstId = Uuid.CreateVersion4();
        var secondId = Uuid.CreateVersion4();
        var store = new InMemoryEventStore();
        await store.AppendAsync(
            new EventStreamAddress("test", "orders", firstId.ToString()),
            0,
            [Committed(new ValueChanged(1), firstId, 1)],
            TestContext.Current.CancellationToken);
        await store.AppendAsync(
            new EventStreamAddress("test", "customers", secondId.ToString()),
            0,
            [Committed(new ValueChanged(2), secondId, 1)],
            TestContext.Current.CancellationToken);
        var pattern = EventStreamPattern.ForPattern("test");

        // Act
        var tail = await store.GetTailCursorAsync(pattern, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(store.CursorAt(pattern, 2), tail);
    }

    /// <summary>
    ///     Verifies ordered append and incremental asynchronous reads.
    /// </summary>
    [Fact]
    public async Task ShouldReadEventsAfterKnownVersionGivenAppended()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "aggregates", id.ToString());
        var store = new InMemoryEventStore();
        var first = Committed(new ValueChanged(40), id, 1);
        var second = Committed(new ValueIncremented(2), id, 2);
        await store.AppendAsync(stream, 0, [first, second], TestContext.Current.CancellationToken);

        var events = new List<DomainEvent>();

        // Act
        await foreach (var ev in store.ReadAsync(stream, 1))
            events.Add(ev.Event);

        // Assert
        Assert.Same(second, Assert.Single(events));
    }

    /// <summary>
    ///     Verifies optimistic concurrency rejects a stale writer without changing history.
    /// </summary>
    [Fact]
    public async Task ShouldRejectAppendGivenExpectedVersionIsStale()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "aggregates", id.ToString());
        var store = new InMemoryEventStore();
        var first = Committed(new ValueChanged(40), id, 1);
        await store.AppendAsync(stream, 0, [first], TestContext.Current.CancellationToken);

        // Act
        var stale = Committed(new ValueIncremented(2), id, 1);

        // Assert
        _ = await Assert.ThrowsAsync<EventStreamConcurrencyException>(async () =>
            await store.AppendAsync(stream, 0, [stale], TestContext.Current.CancellationToken));

        var events = new List<DomainEvent>();

        await foreach (var ev in store.ReadAsync(stream, ct: TestContext.Current.CancellationToken))
            events.Add(ev.Event);


        Assert.Same(first, Assert.Single(events));
    }

    /// <summary>
    ///     Verifies projector reads preserve scope ordering and concrete source streams.
    /// </summary>
    [Fact]
    public async Task ShouldReadRealmPatternFromCheckpointGivenMultipleStreams()
    {
        // Arrange
        var firstId = Uuid.CreateVersion4();
        var secondId = Uuid.CreateVersion4();
        var firstStream = new EventStreamAddress("test", "orders", firstId.ToString());
        var secondStream = new EventStreamAddress("test", "customers", secondId.ToString());
        var store = new InMemoryEventStore();
        await store.AppendAsync(firstStream, 0, [Committed(new ValueChanged(40), firstId, 1)], TestContext.Current.CancellationToken);
        var second = Committed(new ValueChanged(42), secondId, 1);
        await store.AppendAsync(secondStream, 0, [second], TestContext.Current.CancellationToken);

        var pattern = EventStreamPattern.ForPattern("test");
        var records = new List<DomainEventRecord>();

        // Act
        await foreach (var record in store.ReadAsync(pattern, store.CursorAt(pattern, 1),
                           TestContext.Current.CancellationToken))
        {
            records.Add(record);
        }

        // Assert
        var result = Assert.Single(records);
        Assert.Same(second, result.Event);
        Assert.Equal(secondStream, result.Stream);
        Assert.Equal(0UL, result.ResourceOffset);
        Assert.Equal(store.CursorAt(pattern, 2), result.NextCursor);
    }

    /// <summary>Event IDs are stream-local and failed batches leave every scope contiguous.</summary>
    [Fact]
    public async Task ShouldAppendAtomicallyGivenSharedEventIdsAcrossStreams()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var first = new EventStreamAddress("test", "orders", "first");
        var second = new EventStreamAddress("test", "orders", "second");
        var store = new InMemoryEventStore();
        var shared = Committed(new ValueChanged(1), id, 2);
        await store.AppendAsync(first, 0, [shared], TestContext.Current.CancellationToken);
        var other = Committed(new ValueChanged(2), id, 1);
        await store.AppendAsync(second, 0, [other, shared], TestContext.Current.CancellationToken);

        // Act
        var rejected = Committed(new ValueChanged(3), id, 1);

        // Assert
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.AppendAsync(second, 2, [rejected, shared], TestContext.Current.CancellationToken));
        await store.AppendAsync(second, 2, [rejected], TestContext.Current.CancellationToken);
        await store.AppendAsync(first, 1, [Committed(new ValueChanged(4), id, 2)], TestContext.Current.CancellationToken);

        foreach (var pattern in new[]
                     { EventStreamPattern.ForPattern("test"), EventStreamPattern.ForPattern("test", "orders") })
        {
            var records = await store.ReadAsync(pattern, EventCursor.Start, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(Enumerable.Range(1, 5).Select(value => store.CursorAt(pattern, (ulong)value)),
                records.Select(record => record.NextCursor));
            Assert.Equal(new[] { first, second, second, second, first }, records.Select(record => record.Stream));
            Assert.Equal(new ulong[] { 0, 0, 1, 2, 1 }, records.Select(record => record.ResourceOffset));
            Assert.Equal(records.Skip(3), await store.ReadAsync(pattern, store.CursorAt(pattern, 3), TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        }

        var resourcePattern = EventStreamPattern.ForPattern("test", "orders", "second");
        var resource = await store
            .ReadAsync(resourcePattern, EventCursor.Start, TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Enumerable.Range(1, 3).Select(value => store.CursorAt(resourcePattern, (ulong)value)),
            resource.Select(record => record.NextCursor));
        Assert.Equal(new DomainEvent[] { other, shared, rejected }, resource.Select(record => record.Event));
    }

    /// <summary>Verifies an event ID already committed to the stream is rejected without publishing the batch.</summary>
    [Fact]
    public async Task ShouldRejectAppendGivenEventIdAlreadyCommittedToStream()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "aggregates", id.ToString());
        var store = new InMemoryEventStore();
        var first = Committed(new ValueChanged(1), id, 1);
        await store.AppendAsync(stream, 0, [first], TestContext.Current.CancellationToken);

        // Act
        var fresh = Committed(new ValueChanged(2), id, 2);

        // Assert
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.AppendAsync(stream, 1, [fresh, first], TestContext.Current.CancellationToken));
        await store.AppendAsync(stream, 1, [fresh], TestContext.Current.CancellationToken);

        var events = await store.ReadAsync(stream, ct: TestContext.Current.CancellationToken).Select(record => record.Event).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new DomainEvent[] { first, fresh }, events);
    }

    /// <summary>Reading an empty suffix should allocate independently of the number of preceding streams.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldAllocateOnlyForSuffixGivenManyCommittedStreams(bool area)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("test", area ? "orders" : null);
        var id = Uuid.CreateVersion4();

        for (var i = 0; i < 4096; i++)
        {
            var stream = new EventStreamAddress("test", "orders", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await store.AppendAsync(stream, 0, [Committed(new ValueChanged(i), id, 1)], ct);
        }

        var tail = await store.GetTailCursorAsync(pattern, ct);
        var previous = store.CursorAt(pattern, 4095);
        _ = store.ReadAsync(pattern, tail, ct);

        // Act
        var before = GC.GetAllocatedBytesForCurrentThread();
        var empty = store.ReadAsync(pattern, tail, ct);
        var last = store.ReadAsync(pattern, previous, ct);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.True(allocated < 8192, $"Reading the last record and the empty tail allocated {allocated:N0} bytes.");
        Assert.Empty(await empty.ToListAsync(ct));
        Assert.Equal(tail, Assert.Single(await last.ToListAsync(ct)).NextCursor);
    }

    /// <summary>A bounded pass pays for the records consumed even when the history is much larger.</summary>
    [Theory]
    [InlineData("realm")]
    [InlineData("area")]
    [InlineData("resource")]
    public async Task ShouldBoundReadAllocationGivenShortPassOverLongHistory(string scope)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "orders", id.ToString());
        var pattern = EventStreamPattern.ForPattern("test", scope == "realm" ? null : stream.Area,
            scope == "resource" ? stream.Resource : null);
        var events = Enumerable.Range(1, 4096).Select(i => Committed(new ValueChanged(i), id, (ulong)i)).ToArray();
        await store.AppendAsync(stream, 0, events, ct);
        _ = await store.ReadAsync(pattern, EventCursor.Start, ct).FirstAsync(ct);

        // Act
        var before = GC.GetAllocatedBytesForCurrentThread();
        var first = await store.ReadAsync(pattern, EventCursor.Start, ct).FirstAsync(ct);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.Same(events[0], first.Event);
        Assert.Equal(store.CursorAt(pattern, 1), first.NextCursor);
        Assert.True(allocated < 8192, $"Reading one {scope} record allocated {allocated:N0} bytes.");
    }

    /// <summary>Expanding a history keeps existing readers independent and bound to their original end.</summary>
    [Fact]
    public async Task ShouldKeepOriginalPrefixGivenGrowthAndCancelledEnumeration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var store = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "orders", id.ToString());
        var events = Enumerable.Range(1, 32).Select(i => Committed(new ValueChanged(i), id, (ulong)i)).ToArray();
        await store.AppendAsync(stream, 0, events[..2], ct);
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var snapshot = store.ReadAsync(pattern, EventCursor.Start, ct);
        await using var reader = snapshot.GetAsyncEnumerator(cancel.Token);
        _ = await reader.MoveNextAsync();
        await store.AppendAsync(stream, 2, events[2..], ct);
        await cancel.CancelAsync();

        // Act
        var error = await Record.ExceptionAsync(() => reader.MoveNextAsync().AsTask());

        // Assert
        _ = Assert.IsType<OperationCanceledException>(error);
        var captured = await snapshot.ToListAsync(ct);
        Assert.Equal(events[..2], captured.Select(record => record.Event));
        Assert.Equal(store.CursorAt(pattern, 2), captured[^1].NextCursor);
    }

    /// <summary>Each read captures a stable prefix and can resume at the cursor it returned.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldPreserveSnapshotGivenInterleavedAppends(bool area)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEventStore();
        var first = new EventStreamAddress("test", "orders", "a");
        var second = new EventStreamAddress("test", "orders", "b");
        var other = new EventStreamAddress("test", "customers", "c");
        var pattern = EventStreamPattern.ForPattern("test", area ? "orders" : null);
        var id = Uuid.CreateVersion4();
        await store.AppendAsync(first, 0, [Committed(new ValueChanged(1), id, 1)], ct);
        await store.AppendAsync(other, 0, [Committed(new ValueChanged(2), id, 1)], ct);
        await store.AppendAsync(second, 0, [Committed(new ValueChanged(3), id, 1)], ct);
        var snapshot = store.ReadAsync(pattern, EventCursor.Start, ct);
        var tail = await store.GetTailCursorAsync(pattern, ct);
        await store.AppendAsync(first, 1, [Committed(new ValueChanged(4), id, 2)], ct);

        // Act
        var captured = await snapshot.ToListAsync(ct);
        var resumed = await store.ReadAsync(pattern, captured[^1].NextCursor, ct).ToListAsync(ct);

        // Assert
        Assert.Equal(area ? [first, second] : new[] { first, other, second }, captured.Select(record => record.Stream));
        Assert.Equal(tail, captured[^1].NextCursor);
        var next = Assert.Single(resumed);
        Assert.Equal(first, next.Stream);
        Assert.Equal(1UL, next.ResourceOffset);
        Assert.Equal(await store.GetTailCursorAsync(pattern, ct), next.NextCursor);
    }

    /// <summary>Verifies seeding one stream by individual appends allocates near-linearly, not quadratically.</summary>
    [Fact]
    public async Task ShouldAllocateNearLinearlyGivenSeedingOneStreamByIndividualAppends()
    {
        // Arrange
        await SeedAsync(256);
        var small = await SeedAsync(1_024);

        // Act
        var large = await SeedAsync(4_096);


        // Four times the events: linear growth is ~4x, a per-append rebuild of the ID set is ~16x.
        // Assert
        Assert.True(large < small * 8.0, $"4,096 appends allocated {large:N0} bytes vs {small:N0} for 1,024.");
    }

    static async Task<long> SeedAsync(int count)
    {
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "aggregates", id.ToString());
        var store = new InMemoryEventStore();
        var events = Enumerable.Range(1, count).Select(i => Committed(new ValueChanged(i), id, (ulong)i)).ToArray();
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < events.Length; i++)
            await store.AppendAsync(stream, (ulong)i, [events[i]]);


        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    static T Committed<T>(T ev, Uuid aggregateId, ulong aggregateVersion)
        where T : DomainEvent
    {
        ev.AttachMetadata(new DomainEventMetadata(
            Uuid.CreateVersion4(),
            aggregateId,
            aggregateVersion,
            DateTimeOffset.UtcNow));
        return ev;
    }
}
