using System.Diagnostics.Metrics;
using System.Text;

namespace Cntryl.Portia;

/// <summary>Verifies Fitz read telemetry reflects iterator termination truthfully.</summary>
[Collection(TelemetryTestGroup.Name)]
public sealed class FitzEventStoreReadTelemetryTests
{
    /// <summary>Lag follows the last committed source position, including a filtered tail.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ShouldMeasureLagAtCheckpointGivenFilteredTail(bool projector, bool matched)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<ValueAudited>(1, "test.value.audited"));
        var stream = new EventStreamAddress("test", "events", "one").ToString();
        var pattern = EventStreamPattern.ForPattern("test", "events");
        var id = Uuid.CreateVersion4();
        var first = DomainEventSeed.Attach(new ValueChanged(1), id, 1, occurredOn: DateTimeOffset.UnixEpoch);
        var last = DomainEventSeed.Attach(new ValueAudited("tail"), id, 2, occurredOn: DateTimeOffset.UtcNow);
        var head = new StreamReadItem(stream, StreamReadItemKind.Event, new StreamRecord(stream, 0, 0, 0, null,
            serializer.Serialize(first), Encoding.UTF8.GetBytes(stream), 0));
        var tail = new StreamReadItem(stream, StreamReadItemKind.Event, new StreamRecord(stream, 1, 1, 1, null,
            serializer.Serialize(last), Encoding.UTF8.GetBytes(stream), 0));
        var filtered = new StreamReadBatch([
            matched ? head : new StreamReadItem(stream, StreamReadItemKind.Filtered, Offset: 0, Reason: StreamFilteredReason.ServerFilter),
            new StreamReadItem(stream, StreamReadItemKind.Filtered, Offset: 1, Reason: StreamFilteredReason.ServerFilter)
        ], 0, 2, true);
        var source = new FitzEventStore(new Pages(null, filtered, new StreamReadBatch([tail], 1, 2, true)), serializer);
        var client = new FakeKvClient();
        const string route = "kv://test/state/progress";
        var store = new FitzBrokerIntegrationTests.FilteredProjectionStore(client, route, "lag");
        var projection = TestProcessors.Projector(new FitzBrokerIntegrationTests.FilteredProjector(store), store, pattern, "lag");
        var reaction = TestProcessors.Reactor(new FitzBrokerIntegrationTests.FilteredReactor(),
            new FitzKvCheckpointStore(client, route), pattern, "lag");
        var lag = new List<double>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.processor.lag")
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => lag.Add(value));
        listener.Start();

        // Act
        var checkpoint = projector
            ? await new ProjectorRunner(source).RunAsync(projection, ProjectionCheckpoint.Start, ct: ct)
            : await new ReactorRunner(source).RunAsync(reaction, ProjectionCheckpoint.Start, ct: ct);

        // Assert
        Assert.Equal(FitzEventCursor.Encode(pattern.ToString(), 2), checkpoint.Cursor);
        Assert.InRange(Assert.Single(lag), 0, 60);
    }

    /// <summary>Natural exhaustion and consumer disposal are successful and count yielded records.</summary>
    [Theory]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 2)]
    [InlineData(true, true, 1)]
    public async Task ShouldReportSuccessGivenReadEndingByCompletionOrEarlyDisposal(
        bool pattern,
        bool stopEarly,
        long expectedCount
    )
    {
        // Arrange
        var measurements = new Measurements();
        using var listener = measurements.Listen();
        var fixture = CreateStore(new Pages(CreatePage(2)));

        // Act
        if (pattern)
        {
            await foreach (var _ in fixture.Store.ReadAsync(EventStreamPattern.ForPattern("test"), ct: TestContext.Current.CancellationToken))
            {
                if (stopEarly)
                    break;
            }
        }
        else
        {
            await foreach (var _ in fixture.Store.ReadAsync(fixture.Stream, ct: TestContext.Current.CancellationToken))
            {
                if (stopEarly)
                    break;
            }
        }

        // Assert
        Assert.Equal("success", Assert.Single(measurements.Durations).Outcome);
        Assert.Equal(expectedCount, Assert.Single(measurements.Counts));
    }

    /// <summary>Caller cancellation and genuine read failures have distinct outcomes and zero count.</summary>
    [Theory]
    [InlineData(false, true, "canceled")]
    [InlineData(true, true, "canceled")]
    [InlineData(false, false, "fault")]
    [InlineData(true, false, "fault")]
    public async Task ShouldDistinguishCancellationFromFailureGivenCancelledOrFaultedRead(
        bool pattern,
        bool cancel,
        string outcome
    )
    {
        // Arrange
        var measurements = new Measurements();
        using var listener = measurements.Listen();
        using var cancellation = new CancellationTokenSource();

        if (cancel)
            cancellation.Cancel();

        Exception failure = cancel
            ? new OperationCanceledException(cancellation.Token)
            : new IOException("read failed");
        var fixture = CreateStore(new Pages(failure));

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            if (pattern)
            {
                await foreach (var _ in fixture.Store.ReadAsync(EventStreamPattern.ForPattern("test"),
                                   cancellation.Token))
                {
                }
            }
            else
            {
                await foreach (var _ in fixture.Store.ReadAsync(fixture.Stream, cancellation.Token))
                {
                }
            }
        });

        // Assert

        if (cancel)
            _ = Assert.IsType<OperationCanceledException>(error);
        else
            _ = Assert.IsType<IOException>(error);

        Assert.Equal(outcome, Assert.Single(measurements.Durations).Outcome);
        Assert.Empty(measurements.Counts);
    }

    /// <summary>
    ///     A pattern read faults on a record whose writer-supplied stream metadata names a different
    ///     stream than the broker-authoritative route it was stored under.
    /// </summary>
    [Fact]
    public async Task ShouldFaultAPatternReadGivenMetadataThatDisagreesWithTheRecordRoute()
    {
        // Arrange
        var measurements = new Measurements();
        using var listener = measurements.Listen();

        // Act
        var fixture = CreateStore(new Pages(CreatePage(1, new EventStreamAddress("test", "events", "other"))));

        // Assert
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in fixture.Store.ReadAsync(EventStreamPattern.ForPattern("test"), ct: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal("fault", Assert.Single(measurements.Durations).Outcome);
        Assert.Empty(measurements.Counts);
    }

    static (FitzEventStore Store, EventStreamAddress Stream) CreateStore(IStreamClient pages)
    {
        var serializer = TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed"));
        return (new FitzEventStore(pages, serializer), new EventStreamAddress("test", "events", "one"));
    }

    static StreamReadBatch CreatePage(int count, EventStreamAddress? metadataStream = null)
    {
        var stream = new EventStreamAddress("test", "events", "one");
        var serializer = TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed"));
        var items = Enumerable.Range(0, count).Select(index =>
        {
            var ev = new ValueChanged(index);
            ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), Uuid.CreateVersion4(),
                (ulong)index + 1, DateTimeOffset.UtcNow));
            var record = new StreamRecord(stream.ToString(), (ulong)index, (ulong)index, (ulong)index,
                (ulong)index, serializer.Serialize(ev).ToArray(),
                Encoding.UTF8.GetBytes((metadataStream ?? stream).ToString()), 0);
            return new StreamReadItem(stream.ToString(), 0, record, (ulong)index,
                (ulong)index, (ulong)index);
        }).ToArray();
        return new StreamReadBatch(items, 0, (ulong)count, true);
    }

    sealed class Measurements
    {
        public List<(string Scope, string Outcome)> Durations { get; } = [];
        public List<long> Counts { get; } = [];

        public MeterListener Listen()
        {
            var listener = new MeterListener
            {
                InstrumentPublished = (instrument, current) =>
                {
                    if (instrument.Meter.Name == PortiaTelemetry.SourceName &&
                        instrument.Name is "portia.event_store.operation.duration" or
                            "portia.event_store.event.count")
                    {
                        current.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                var values = tags.ToArray();

                if (Equals(values[0].Value, "read"))
                    Durations.Add(((string)values[1].Value!, (string)values[2].Value!));
            });
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                if (Equals(tags[0].Value, "read"))
                    Counts.Add(value);
            });
            listener.Start();
            return listener;
        }
    }

    sealed class Pages(Exception? failure = null, StreamReadBatch? page = null, StreamReadBatch? proof = null) : IStreamClient
    {
        readonly Exception? _failure = failure;
        readonly StreamReadBatch? _page = page;

        public Pages(StreamReadBatch page) : this(null, page)
        {
        }

        public IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            CancellationToken ct = default
        ) =>
            _failure is null ? new[] { startOffset == 1 && proof is not null ? proof : _page! }.ToAsyncEnumerable() : throw _failure;

        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
