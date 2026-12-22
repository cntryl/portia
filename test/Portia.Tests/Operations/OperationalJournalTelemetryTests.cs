using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Cntryl.Portia;

/// <summary>Each journal transition reports how long its write took and how many bytes it stored.</summary>
public sealed class OperationalJournalTelemetryTests
{
    /// <summary>A reactor's transitions each record one write duration and record size.</summary>
    [Fact]
    public async Task ShouldMeasureEachTransitionGivenJournaledReactor()
    {
        // Arrange
        const string processor = "measured-reactor";
        using var listener = Listen(processor, out var measurements);
        var client = new FakeKvClient();
        var journal = new FitzOperationalStore(client, "kv://test/state/progress");
        var (session, records) = await AcquireAsync(journal, processor, ProcessorKinds.Reactor);
        var ct = TestContext.Current.CancellationToken;

        // Act
        _ = await session.BeginAsync(records, ProjectionCheckpoint.Start, ct);
        await session.CommitReactionAsync(journal, ProjectionCheckpoint.Start, new ProjectionCheckpoint(records[^1].NextCursor), ct);
        _ = await session.BeginAsync(records, new ProjectionCheckpoint(records[^1].NextCursor), ct);
        await session.RecordFailureAsync(new InvalidOperationException("offline"), null, ct);

        // Assert
        string[] transitions = ["ownership-acquisition", "attempt-start", "reactor-completion", "attempt-start", "failure-recording"];
        Assert.Equal(transitions.Select(transition => (transition, (string?)"success")),
            measurements.Where(item => item.Name == "portia.journal.write.duration").Select(item => (item.Transition, item.Outcome)));
        var sizes = measurements.Where(item => item.Name == "portia.journal.record.size").ToArray();
        Assert.Equal(transitions, sizes.Select(item => item.Transition));
        Assert.All(sizes, item => Assert.InRange(item.Value, 100, 10_000));
    }

    /// <summary>A projector reports its confirmation separately from its attempt start.</summary>
    [Fact]
    public async Task ShouldMeasureConfirmationGivenJournaledProjector()
    {
        // Arrange
        const string processor = "measured-projector";
        using var listener = Listen(processor, out var measurements);
        var journal = new FitzOperationalStore(new FakeKvClient(), "kv://test/state/progress");
        var (session, records) = await AcquireAsync(journal, processor, ProcessorKinds.Projector);
        var ct = TestContext.Current.CancellationToken;

        // Act
        _ = await session.BeginAsync(records, ProjectionCheckpoint.Start, ct);
        await session.ConfirmProjectionAsync(new ProjectionCheckpoint(records[^1].NextCursor), ct);

        // Assert
        Assert.Equal(["ownership-acquisition", "attempt-start", "projector-confirmation"],
            measurements.Where(item => item.Name == "portia.journal.record.size").Select(item => item.Transition));
    }

    /// <summary>A failed write records its duration and outcome, but no size because nothing was stored.</summary>
    [Fact]
    public async Task ShouldRecordFaultWithoutSizeGivenUnavailableJournal()
    {
        // Arrange
        const string processor = "measured-outage";
        var journal = new MemoryOperationalStore();
        var (session, records) = await AcquireAsync(journal, processor, ProcessorKinds.Reactor);
        using var listener = Listen(processor, out var measurements);
        using var stop = new CancellationTokenSource();
        journal.BeforeExchange = () =>
        {
            stop.Cancel();
            throw new IOException("offline");
        };

        // Act
        var error = await Record.ExceptionAsync(() =>
            session.BeginAsync(records, ProjectionCheckpoint.Start, stop.Token).AsTask());

        // Assert
        _ = Assert.IsType<IOException>(error);
        var write = Assert.Single(measurements);
        Assert.Equal(("portia.journal.write.duration", "attempt-start", "fault"), (write.Name, write.Transition, write.Outcome));
    }

    static async Task<(OperationalSession Session, DomainEventRecord[] Records)> AcquireAsync(
        IOperationalStore journal,
        string processor,
        string kind
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var target = new OperationalTarget(processor, "stream://test/measured/*", OperationalScope.Global);
        var session = new OperationalSession(journal, new OperationalOptions(), TimeProvider.System);
        await session.AcquireAsync(target, kind, new OperationalProcessingSettings(512, 4096, 10, 1, 1),
            ProjectionCheckpoint.Start, ct);
        var events = new InMemoryEventStore();
        var aggregate = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("test", "measured", aggregate.ToString()), 0,
            [DomainEventSeed.Attach(new ValueChanged(1), aggregate, 1)], ct);
        return (session, await events.ReadAsync(target.Identity.Pattern, EventCursor.Start, ct).ToArrayAsync(ct));
    }

    static MeterListener Listen(string processor, out ConcurrentQueue<Measurement> measurements)
    {
        var captured = new ConcurrentQueue<Measurement>();
        measurements = captured;
        var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, meter) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName &&
                    instrument.Name.StartsWith("portia.journal.", StringComparison.Ordinal))
                {
                    meter.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Capture(instrument, value, tags));
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Capture(instrument, value, tags));
        listener.Start();
        return listener;

        void Capture(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var values = tags.ToArray().ToDictionary(tag => tag.Key, tag => (string?)tag.Value);

            // Other tests write journals in parallel on the same process-wide meter.
            if (values["portia.component.name"] == processor)
            {
                captured.Enqueue(new Measurement(instrument.Name, value, values["portia.transition"]!,
                    values.GetValueOrDefault("portia.outcome")));
            }
        }
    }

    sealed record Measurement(string Name, double Value, string Transition, string? Outcome);
}
