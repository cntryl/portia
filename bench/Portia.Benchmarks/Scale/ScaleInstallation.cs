using System.Diagnostics;
using System.Runtime.CompilerServices;
using Cntryl.Fitz;
using Cntryl.Portia.Testing;

namespace Cntryl.Portia;

enum InstallationReadMode
{
    Standard,
    Full,
    Filtered
}

// The qualification keeps the installation's three prerequisite phases ahead of domain baselines.
sealed record ScaleInstallation(
    ScaleShape Shape,
    int EventCount,
    int ApiRoutes,
    int? MaximumConcurrentPasses = null,
    InstallationReadMode ReadMode = InstallationReadMode.Standard,
    // Reactor slots below this dispatch a command; the rest keep the direct effect.
    int CommandReactors = 0
)
{
    long _emitTicks;

    internal TimeSpan? Emit
    {
        get
        {
            var ticks = Interlocked.Read(ref _emitTicks);
            return ticks == 0 ? null : TimeSpan.FromTicks(ticks);
        }
    }

    internal void RecordEmission(TimeSpan elapsed) => Interlocked.Exchange(ref _emitTicks, elapsed.Ticks);

    internal int AreaIndex(int index) => index % Shape.Areas;

    internal static Guid Fact(int index) => new(index, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);

    // Select one in five within each area, leaving a trailing range of skipped positions.
    internal bool IsHandled(int index) => ReadMode == InstallationReadMode.Standard || index / Shape.Areas % 5 == 0;

    internal IEnumerable<Guid> FactsForArea(int area, bool handled = true) =>
        Enumerable.Range(0, EventCount).Where(index => AreaIndex(index) == area && IsHandled(index) == handled).Select(Fact);
}

sealed class ScaleInstallationBootstrap(IEventStore events, ScaleInstallation installation) : IBootstrapHandler
{
    static readonly string UnrelatedPayload = new('x', 256);

    public async ValueTask<Result> HandleAsync(CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        await WritePhaseAsync(0, 1, ct); // Initial user.
        await WritePhaseAsync(1, 8, ct); // Roles.
        await WritePhaseAsync(9, 64, ct); // Permission assignments.
        await WritePhaseAsync(73, installation.EventCount - 73, ct);
        installation.RecordEmission(Stopwatch.GetElapsedTime(started));
        return Result.Success;
    }

    Task WritePhaseAsync(int start, int count, CancellationToken ct)
    {
        var chunks = Enumerable.Range(start, count)
            .GroupBy(installation.AreaIndex)
            .SelectMany(area => area.Chunk(128));
        return Parallel.ForEachAsync(chunks,
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 8 }, WriteAsync);
    }

    ValueTask WriteAsync(int[] indices, CancellationToken ct)
    {
        var id = Uuid.CreateVersion4();
        var shape = installation.Shape;
        var route = new EventStreamAddress(shape.Tenant(0), shape.Area(installation.AreaIndex(indices[0])), id.ToString());
        var records = indices.Select((index, position) => DomainEventSeed.Attach(installation.IsHandled(index)
            ? (DomainEvent)new ScaleBenchmarkEvent(ScaleInstallation.Fact(index))
            : new ScaleInstallationNoise(ScaleInstallation.Fact(index), UnrelatedPayload), id, (ulong)position + 1)).ToArray();
        return events.AppendAsync(route, 0, records, ct);
    }
}

[Discriminator("benchmark.scale_installation_noise", 1)]
sealed record ScaleInstallationNoise(Guid Probe, string Value) : DomainEvent;

// Preserve the source's native cursor and progress operations while exercising the ordinary replay path.
sealed class InstallationFullReader(FitzEventStore source) : IDomainEventReader, IDomainEventProgressReader, IDomainEventCursorComparer
{
    public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
        source.ReadAsync(stream, fromOffset, ct);

    public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
        source.ReadAsync(pattern, cursor, ct);

    public ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct) =>
        source.ReadRecordAsync(stream, offset, ct);

    public ValueTask<EventCursor> GetTailCursorAsync(EventStreamPattern pattern, CancellationToken ct = default) =>
        source.GetTailCursorAsync(pattern, ct);

    public ValueTask<EventStreamProgress> GetProgressAsync(EventStreamPattern pattern, EventCursor position, CancellationToken ct = default) =>
        source.GetProgressAsync(pattern, position, ct);

    public int Compare(EventStreamPattern pattern, EventCursor left, EventCursor right) =>
        source.Compare(pattern, left, right);
}

sealed class InstallationStreamReads(IStreamClient inner) : IStreamClient
{
    long _eventBodyBytes;
    long _filteredReads;

    internal long EventBodyBytes => Interlocked.Read(ref _eventBodyBytes);
    internal long FilteredReads => Interlocked.Read(ref _filteredReads);

    public async IAsyncEnumerable<StreamReadBatch> ReadAsync(
        string route,
        ulong startOffset,
        StreamReadMode mode,
        StreamReadOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        if (options?.Filter is not null)
            Interlocked.Increment(ref _filteredReads);

        await foreach (var page in inner.ReadAsync(route, startOffset, mode, options, ct))
        {
            Interlocked.Add(ref _eventBodyBytes, page.Records.Sum(record => (long)record.Body.Length));
            yield return page;
        }
    }

    public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
        inner.MetadataAsync(route, ct);

    public Task<IStreamSession> BeginAsync(string route, ReadOnlyMemory<byte>? ingestMetadata = null, CancellationToken ct = default) =>
        inner.BeginAsync(route, ingestMetadata, ct);

    public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) => inner.PeekAsync(route, ct);

    public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
        inner.SubscribeAsync(pattern, ct);
}

[Discriminator("benchmark.scale_installation_status")]
sealed record ScaleInstallationStatus : IRequest<int>, IReadOnlyRequest;

sealed class ScaleInstallationStatusHandler : IRequestHandler<ScaleInstallationStatus, int>
{
    public ValueTask<Result<int>> HandleAsync(IRequestContext<ScaleInstallationStatus> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<int>.Success(1));
}
