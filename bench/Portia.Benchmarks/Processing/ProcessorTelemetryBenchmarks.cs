using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>Reports what one reactor batch's span costs, when every event came from its own command.</summary>
[MemoryDiagnoser]
public class ProcessorTelemetryBenchmarks : IDisposable
{
    readonly Checkpoints _checkpoints = new();
    ActivityListener? _listener;
    Reactor _reactor = null!;
    ReactorRunner _runner = null!;

    /// <summary>Gets or sets the number of events in the measured batch.</summary>
    [Params(1, 512)]
    public int EventCount { get; set; }

    /// <summary>Gets or sets whether a listener samples every span with all its data.</summary>
    [Params(false, true)]
    public bool Listening { get; set; }

    /// <inheritdoc />
    public void Dispose()
    {
        _listener?.Dispose();
        _listener = null;
        GC.SuppressFinalize(this);
    }

    /// <summary>Creates source records that each carry a different trace, which is the most linking work.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var aggregate = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("bench", "traced", aggregate.ToString());
        var records = Enumerable.Range(0, EventCount).Select(index =>
        {
            var ev = new ProcessorBenchmarkEvent(index);
            ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregate, (ulong)index + 1,
                DateTimeOffset.UnixEpoch)
            {
                TraceParent = $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-01"
            });
            return new DomainEventRecord(stream, ev, (ulong)index,
                new EventCursor((index + 1).ToString(CultureInfo.InvariantCulture)));
        }).ToArray();
        _runner = new ReactorRunner(new Reader(records));
        _reactor = BenchmarkProcessors.Reactor(new ReactorDispatchBenchmarks.BatchBenchmarkReactor(), _checkpoints,
            EventStreamPattern.ForPattern("bench"), "traced");

        if (!Listening)
            return;

        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PortiaTelemetry.SourceName,
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>Removes the process-wide listener after the benchmark case.</summary>
    [GlobalCleanup]
    public void Cleanup() => Dispose();

    /// <summary>Reads, handles, and checkpoints one batch.</summary>
    [Benchmark]
    public ValueTask<ProjectionCheckpoint> Batch()
    {
        _checkpoints.Current = ProjectionCheckpoint.Start;
        return _runner.RunPassAsync(_reactor, ProjectionCheckpoint.Start, ProjectionRunOptions.Default);
    }

    sealed class Reader(DomainEventRecord[] records) : IDomainEventReader
    {
        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            Read(ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            Read(ct);

        async IAsyncEnumerable<DomainEventRecord> Read([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var record in records)
            {
                ct.ThrowIfCancellationRequested();
                yield return record;
            }

            await Task.CompletedTask;
        }
    }

    sealed class Checkpoints : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        internal ProjectionCheckpoint Current { get; set; }

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            ValueTask.FromResult(Current);

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            Current = checkpoint;
            return ValueTask.CompletedTask;
        }

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        ) => SaveAsync(identity, checkpoint, ct);
    }
}
