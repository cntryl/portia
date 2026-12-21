using System.Diagnostics;
using Cntryl.Portia.Testing;

namespace Cntryl.Portia;

// The qualification keeps the installation's three prerequisite phases ahead of domain baselines.
sealed record ScaleInstallation(
    ScaleShape Shape,
    int EventCount,
    int ApiRoutes,
    int? MaximumConcurrentPasses = null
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

    internal IEnumerable<Guid> FactsForArea(int area) =>
        Enumerable.Range(0, EventCount).Where(index => AreaIndex(index) == area).Select(Fact);
}

sealed class ScaleInstallationBootstrap(IEventStore events, ScaleInstallation installation) : IBootstrapHandler
{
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
        var records = indices.Select((index, position) =>
            DomainEventSeed.Attach(new ScaleBenchmarkEvent(ScaleInstallation.Fact(index)), id, (ulong)position + 1)).ToArray();
        return events.AppendAsync(route, 0, records, ct);
    }
}

[Discriminator("benchmark.scale_installation_status")]
sealed record ScaleInstallationStatus : IRequest<int>, IReadOnlyRequest;

sealed class ScaleInstallationStatusHandler : IRequestHandler<ScaleInstallationStatus, int>
{
    public ValueTask<Result<int>> HandleAsync(IRequestContext<ScaleInstallationStatus> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<int>.Success(1));
}
