using System.Globalization;
using System.Runtime.CompilerServices;
using Cntryl.Portia.Testing;

namespace Cntryl.Portia;

/// <summary>Measures reactor runner overhead over an in-memory event source and checkpoint store.</summary>
[MemoryDiagnoser]
public partial class ReactorDispatchBenchmarks
{
    readonly BenchmarkCheckpointStore _checkpoints = new();
    readonly BenchmarkReader _reader = new();
    BatchBenchmarkReactor _batch = null!;
    ReactorRunner _runner = null!;
    SingleBenchmarkReactor _single = null!;

    /// <summary>Gets or sets the number of events processed by each invocation.</summary>
    [Params(1, 32, 512)]
    public int EventCount { get; set; }

    /// <summary>Creates stable, fully identified source records.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var aggregateId = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("bench", "events", aggregateId.ToString());
        _reader.Records = Enumerable.Range(0, EventCount).Select(index =>
        {
            var ev = DomainEventSeed.Attach(new ProcessorBenchmarkEvent(index), aggregateId, (ulong)index + 1,
                occurredOn: DateTimeOffset.UnixEpoch);
            return new DomainEventRecord(stream, ev, (ulong)index,
                new EventCursor((index + 1).ToString(CultureInfo.InvariantCulture)));
        }).ToArray();
        _runner = new ReactorRunner(_reader);
        _single = new SingleBenchmarkReactor(_checkpoints);
        _batch = new BatchBenchmarkReactor(_checkpoints);
    }

    /// <summary>Reacts to and checkpoints every event individually.</summary>
    [Benchmark(Baseline = true)]
    public ValueTask<ProjectionCheckpoint> SingleEvent()
    {
        _checkpoints.Reset();
        return _runner.RunPassAsync(_single, ProjectionCheckpoint.Start, ProjectionRunOptions.Default);
    }

    /// <summary>Reacts to all available events and checkpoints once.</summary>
    [Benchmark]
    public ValueTask<ProjectionCheckpoint> Batch()
    {
        _checkpoints.Reset();
        return _runner.RunPassAsync(_batch, ProjectionCheckpoint.Start,
            new ProjectionRunOptions { MaxBatchSize = EventCount });
    }

    sealed class BenchmarkReader : IDomainEventReader
    {
        public DomainEventRecord[] Records { get; set; } = [];

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset,
            CancellationToken ct
        ) => Read(ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            CancellationToken ct
        ) => Read(ct);

        async IAsyncEnumerable<DomainEventRecord> Read([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var record in Records)
            {
                ct.ThrowIfCancellationRequested();
                yield return record;
            }

            await Task.CompletedTask;
        }
    }

    sealed class BenchmarkCheckpointStore : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        ProjectionCheckpoint _checkpoint;

        public void Reset() => _checkpoint = ProjectionCheckpoint.Start;

        public ValueTask<ProjectionCheckpoint> LoadAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        ) => ValueTask.FromResult(_checkpoint);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            _checkpoint = checkpoint;
            return ValueTask.CompletedTask;
        }

        ValueTask IConditionalProjectionCheckpointStore.SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();

            if (_checkpoint != expected)
                throw new ProjectionConcurrencyException("stale checkpoint");

            _checkpoint = checkpoint;
            return ValueTask.CompletedTask;
        }
    }

    internal sealed partial class SingleBenchmarkReactor(IProjectionCheckpointStore checkpoints)
        : Reactor(checkpoints, EventStreamPattern.ForPattern("bench")), IReactorHandler<ProcessorBenchmarkEvent>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ProcessorBenchmarkEvent> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed partial class BatchBenchmarkReactor(IProjectionCheckpointStore checkpoints)
        : BatchReactor(checkpoints, EventStreamPattern.ForPattern("bench")), IBatchReactorHandler<ProcessorBenchmarkEvent>
    {
        public ValueTask<Result> HandleAsync(
            IReadOnlyList<IReactorContext<ProcessorBenchmarkEvent>> contexts,
            CancellationToken ct
        ) => ValueTask.FromResult(Result.Success);
    }
}
