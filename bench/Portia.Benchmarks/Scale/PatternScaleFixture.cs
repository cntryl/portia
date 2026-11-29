using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Serialization;
using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

[Discriminator("benchmark.scale_event", 1)]
sealed record ScaleBenchmarkEvent(Guid Probe) : DomainEvent;

[PortiaJsonContext]
[JsonSerializable(typeof(ScaleBenchmarkEvent))]
sealed partial class ScaleBenchmarkJsonContext : JsonSerializerContext;

// A workload is identified by its component type, so each processor slot needs a distinct closed type.
// Three digit parameters give up to 1,000 projector and 1,000 reactor slots from ten marker types.
interface IScaleDigit
{
    static abstract int Value { get; }
}

sealed class D0 : IScaleDigit { public static int Value => 0; }
sealed class D1 : IScaleDigit { public static int Value => 1; }
sealed class D2 : IScaleDigit { public static int Value => 2; }
sealed class D3 : IScaleDigit { public static int Value => 3; }
sealed class D4 : IScaleDigit { public static int Value => 4; }
sealed class D5 : IScaleDigit { public static int Value => 5; }
sealed class D6 : IScaleDigit { public static int Value => 6; }
sealed class D7 : IScaleDigit { public static int Value => 7; }
sealed class D8 : IScaleDigit { public static int Value => 8; }
sealed class D9 : IScaleDigit { public static int Value => 9; }

interface IScaleSlot
{
    static abstract int Index { get; }
}

sealed class ScaleSlot<THundreds, TTens, TOnes> : IScaleSlot
    where THundreds : IScaleDigit
    where TTens : IScaleDigit
    where TOnes : IScaleDigit
{
    public static int Index => THundreds.Value * 100 + TTens.Value * 10 + TOnes.Value;

    static readonly Type[] Digits =
        [typeof(D0), typeof(D1), typeof(D2), typeof(D3), typeof(D4), typeof(D5), typeof(D6), typeof(D7), typeof(D8), typeof(D9)];

    internal static Type For(int index) =>
        typeof(ScaleSlot<,,>).MakeGenericType(Digits[index / 100], Digits[index / 10 % 10], Digits[index % 10]);
}

/// <summary>The shape of one measured row. Static because processor base constructors bind their source.</summary>
sealed record ScaleShape(string Run, int Projectors, int Reactors, int Areas, int Tenants)
{
    internal static ScaleShape Current { get; set; } = new("unset", 0, 0, 1, 0);

    internal int Workloads => (Projectors + Reactors) * Tenants;
    internal string Area(int slot) => $"area-{slot % Areas}";
    internal string Tenant(int index) => $"{Run}-t{index}";
    internal string ProjectionRoute => $"kv://{Run}/scale/projections";
    internal string CheckpointRoute => $"kv://{Run}/scale/checkpoints";
    internal string MembershipSelector => $"lease://{Run}/members/*";

    // Every processor in an area handles each event appended to it in a tenant.
    internal int ProcessorsInArea(string area)
    {
        var count = 0;

        for (var slot = 0; slot < Projectors; slot++)
            count += Area(slot) == area ? 1 : 0;

        for (var slot = 0; slot < Reactors; slot++)
            count += Area(slot) == area ? 1 : 0;

        return count;
    }
}

/// <summary>Counts work the harness can observe directly from processor code.</summary>
sealed class ScaleCounters
{
    long _checkpointLoads;
    long _batches;
    long _commits;
    long _handled;

    internal long CheckpointLoads => Interlocked.Read(ref _checkpointLoads);
    internal long Batches => Interlocked.Read(ref _batches);
    internal long Commits => Interlocked.Read(ref _commits);
    internal long Handled => Interlocked.Read(ref _handled);

    internal void CheckpointLoaded() => Interlocked.Increment(ref _checkpointLoads);
    internal void BatchStarted() => Interlocked.Increment(ref _batches);
    internal void Committed() => Interlocked.Increment(ref _commits);
    internal void HandledOne() => Interlocked.Increment(ref _handled);
}

/// <summary>Tracks probe events from append until every processor in the target area handled them.</summary>
sealed class ScaleObservations(Action<Guid>? report = null)
{
    readonly ConcurrentDictionary<Guid, Probe> _probes = new();

    internal Probe Track(Guid id, int expected)
    {
        var probe = new Probe(expected);
        _probes[id] = probe;
        return probe;
    }

    internal void Handled(Guid id)
    {
        report?.Invoke(id);

        if (_probes.TryGetValue(id, out var probe))
            probe.Handled();
    }

    internal sealed class Probe(int expected)
    {
        readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _handled;
        long _first;

        internal long Appended { get; set; }
        internal long First => Interlocked.Read(ref _first);
        internal long Last { get; private set; }
        internal Task Done => _done.Task;

        internal void Handled()
        {
            var now = Stopwatch.GetTimestamp();
            _ = Interlocked.CompareExchange(ref _first, now, 0);

            if (Interlocked.Increment(ref _handled) == expected)
            {
                Last = now;
                _done.TrySetResult();
            }
        }
    }
}

sealed class ScaleProjection<TSlot>(IKvClient kv, ScaleCounters counters)
    : FitzKvProjectionStore(kv, ScaleShape.Current.ProjectionRoute, $"scale-projector-{TSlot.Index}"), IProjectionStore
    where TSlot : IScaleSlot
{
    ValueTask<ProjectionCheckpoint> IProjectionStore.LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct)
    {
        counters.CheckpointLoaded();
        return LoadCheckpointAsync(identity, ct);
    }

    async ValueTask<IProjectionBatch> IProjectionStore.BeginAsync(ProjectionBatchContext context, CancellationToken ct)
    {
        counters.BatchStarted();
        return new CountedBatch(await BeginAsync(context, ct), counters);
    }

    internal Task StoreAsync(Guid probe, CancellationToken ct) =>
        Transaction.PutAsync(probe.ToByteArray(), "applied"u8.ToArray(), ct);

    sealed class CountedBatch(IProjectionBatch batch, ScaleCounters counters) : IProjectionBatch
    {
        public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            await batch.CommitAsync(checkpoint, ct);
            counters.Committed();
        }

        public ValueTask DisposeAsync() => batch.DisposeAsync();
    }
}

sealed class ScaleProjector<TSlot>(ScaleProjection<TSlot> store, ScaleObservations observations, ScaleCounters counters)
    : Projector(store, EventStreamPattern.ForTenant(ScaleShape.Current.Area(TSlot.Index)), $"scale-projector-{TSlot.Index}")
    where TSlot : IScaleSlot
{
    protected override async ValueTask<Result> ProjectEventAsync(
        DomainEventRecord record,
        IProjectorContext context,
        CancellationToken ct
    )
    {
        var probe = ((ScaleBenchmarkEvent)record.Event).Probe;
        await store.StoreAsync(probe, ct);
        counters.HandledOne();
        observations.Handled(probe);
        return Result.Success;
    }
}

sealed class ScaleReactor<TSlot>(IProjectionCheckpointStore checkpoints, ScaleObservations observations, ScaleCounters counters)
    : Reactor(checkpoints, EventStreamPattern.ForTenant(ScaleShape.Current.Area(TSlot.Index)), $"scale-reactor-{TSlot.Index}")
    where TSlot : IScaleSlot
{
    protected override ValueTask<Result> ReactToEventAsync(
        DomainEventRecord record,
        IExecutionContext context,
        CancellationToken ct
    )
    {
        counters.HandledOne();
        observations.Handled(((ScaleBenchmarkEvent)record.Event).Probe);
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>One worker process hosting every per-tenant workload of a shape.</summary>
sealed class ScaleHost : IAsyncDisposable
{
    static readonly MethodInfo AddProjector = Overload(nameof(PortiaBuilder.AddProjector));
    static readonly MethodInfo AddReactor = Overload(nameof(PortiaBuilder.AddReactor));
    readonly IHost _host;

    internal ScaleHost(
        FitzClient client,
        ScaleShape shape,
        ScaleObservations observations,
        ScaleCounters counters,
        ILoggerProvider exceptions,
        TimeSpan? leaseTtl = null,
        bool operations = false,
        FitzClient? coordination = null
    )
    {
        ScaleShape.Current = shape;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.AddProvider(exceptions);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var services = builder.Services;
        services.AddSingleton(observations);
        services.AddSingleton(counters);
        services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(
            Enumerable.Range(0, shape.Tenants).Select(index => new TenantId(shape.Tenant(index)))));
        services.AddSingleton<IEventStore>(new FitzEventStore(client.Stream, new JsonDomainEventSerializer(
            new DomainEventTypeCatalog().Register<ScaleBenchmarkEvent>(1, "benchmark.scale_event"),
            null, ScaleBenchmarkJsonContext.Default.Options)));
        var portia = services.AddPortia().UseFitzClient(client, fitz => fitz.DisableRequestWorkers()
            .UseCoordinationWhen(coordination)
            .UseFleet(new FleetRunOptions
            {
                MembershipSelector = shape.MembershipSelector,
                LeaseTtl = leaseTtl ?? TimeSpan.FromSeconds(30)
            })
            .UseReactorCheckpoints(operations, shape));

        for (var slot = 0; slot < shape.Projectors; slot++)
        {
            var type = ScaleSlot<D0, D0, D0>.For(slot);
            services.AddScoped(typeof(ScaleProjection<>).MakeGenericType(type));
            _ = AddProjector.MakeGenericMethod(typeof(ScaleProjector<>).MakeGenericType(type))
                .Invoke(portia, [$"scale-projector-{slot}", WorkloadScope.PerTenant, null]);
        }

        for (var slot = 0; slot < shape.Reactors; slot++)
        {
            var type = ScaleSlot<D0, D0, D0>.For(slot);
            _ = AddReactor.MakeGenericMethod(typeof(ScaleReactor<>).MakeGenericType(type))
                .Invoke(portia, [$"scale-reactor-{slot}", WorkloadScope.PerTenant, null]);
        }

        _ = portia.AddWorkers();
        _host = builder.Build();
    }

    internal IEventStore Events => _host.Services.GetRequiredService<IEventStore>();

    internal Task StartAsync(CancellationToken ct) => _host.StartAsync(ct);

    internal async Task<TimeSpan> StopAsync()
    {
        var started = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await _host.StopAsync(deadline.Token);
        return Stopwatch.GetElapsedTime(started);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is IAsyncDisposable asyncHost)
            await asyncHost.DisposeAsync();
        else
            _host.Dispose();
    }

    static MethodInfo Overload(string name) => typeof(PortiaBuilder).GetMethods().Single(method =>
        method.Name == name && method.IsGenericMethodDefinition
                            && method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(
                                [typeof(string), typeof(WorkloadScope), typeof(Action<WorkloadOptions>)]));
}

static class ScaleFitzBuilderExtensions
{
    // Production AddFitz opens its own coordination client; the harness borrows clients, so it supplies one.
    internal static PortiaFitzBuilder UseCoordinationWhen(this PortiaFitzBuilder fitz, FitzClient? coordination) =>
        coordination is null ? fitz : fitz.UseCoordinationClient(coordination);

    // The operational journal owns reactor checkpoints when enabled, so the two are alternatives.
    internal static PortiaFitzBuilder UseReactorCheckpoints(this PortiaFitzBuilder fitz, bool operations, ScaleShape shape) =>
        operations ? fitz.UseOperations($"kv://{shape.Run}/scale/operations") : fitz.UseKvCheckpoints(shape.CheckpointRoute);
}
