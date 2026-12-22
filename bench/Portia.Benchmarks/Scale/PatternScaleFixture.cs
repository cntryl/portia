using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Serialization;
using Cntryl.Fitz;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

[Discriminator("benchmark.scale_event", 1)]
sealed record ScaleBenchmarkEvent(Guid Probe) : DomainEvent;

[JsonSerializable(typeof(ScaleBenchmarkEvent))]
[JsonSerializable(typeof(ScaleInstallationNoise))]
[JsonSerializable(typeof(ScaleFactSettled))]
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
    internal static string WorkerId(int index) => $"worker-{index}";
    internal static string EffectRoute(string tenant, int slot) => $"kv://{tenant}/scale/effects-{slot}";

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
    long _effectBatches;

    internal long CheckpointLoads => Interlocked.Read(ref _checkpointLoads);
    internal long Batches => Interlocked.Read(ref _batches);
    internal long Commits => Interlocked.Read(ref _commits);
    internal long Handled => Interlocked.Read(ref _handled);
    internal long EffectBatches => Interlocked.Read(ref _effectBatches);

    internal void CheckpointLoaded() => Interlocked.Increment(ref _checkpointLoads);
    internal void BatchStarted() => Interlocked.Increment(ref _batches);
    internal void Committed() => Interlocked.Increment(ref _commits);
    internal void HandledOne() => Interlocked.Increment(ref _handled);

    internal void EffectsCommitted(int count)
    {
        Interlocked.Increment(ref _effectBatches);
        Interlocked.Add(ref _handled, count);
    }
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

/// <summary>The application port each scale projector slot stores through.</summary>
interface IScaleProjection<TSlot>
    where TSlot : IScaleSlot
{
    Task StoreAsync(Guid probe, CancellationToken ct);
}

sealed class ScaleProjection<TSlot>(IKvClient kv, ScaleCounters counters, string name)
    : FitzKvProjectionStore(kv, ScaleShape.Current.ProjectionRoute, name),
        IProjectionStore, IScaleProjection<TSlot>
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

    public Task StoreAsync(Guid probe, CancellationToken ct) =>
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

// Slots are closed generic types, which the dispatch generator does not see, so each closed
// type installs the same hand-written dispatch the generator emits for ordinary handlers.
sealed class ScaleProjector<TSlot>(IScaleProjection<TSlot> store, ScaleObservations observations, ScaleCounters counters)
    : IProjector
    where TSlot : IScaleSlot
{
    internal static void RegisterDispatch() => ProjectorDispatch<ScaleProjector<TSlot>>.RegisterGenerated(
        static (projector, records, batch, ct) => projector.ProjectAsync(records, batch, ct), (typeof(ScaleBenchmarkEvent), "ScaleBenchmarkEvent [single]"));

    async ValueTask<Result> ProjectAsync(IReadOnlyList<DomainEventRecord> records, IProjectorContext batch, CancellationToken ct)
    {
        foreach (var record in records)
        {
            if (record.Event is not ScaleBenchmarkEvent { Probe: var probe })
                continue;

            await store.StoreAsync(probe, ct);
            counters.HandledOne();
            observations.Handled(probe);
        }

        return Result.Success;
    }
}

sealed class ScaleReactor<TSlot>(ScaleObservations observations, ScaleCounters counters, IKvClient kv) : IReactor
    where TSlot : IScaleSlot
{
    static readonly ReadOnlyMemory<byte> Applied = "applied"u8.ToArray();

    internal static void RegisterDispatch() => ReactorDispatch<ScaleReactor<TSlot>>.RegisterGenerated(
        static (reactor, contexts, ct) => reactor.ReactAsync(contexts, ct), true, (typeof(ScaleBenchmarkEvent), "ScaleBenchmarkEvent [batch]"));

    async ValueTask<Result> ReactAsync(IReadOnlyList<IReactorContext> contexts, CancellationToken ct)
    {
        var probes = contexts.Select(context => context.Source.Event).OfType<ScaleBenchmarkEvent>()
            .Select(domainEvent => domainEvent.Probe).ToArray();

        if (probes.Length == 0)
            return Result.Success;

        // This workload is bound to one tenant. Replaying it writes the same effect keys.
        var route = ScaleShape.EffectRoute(contexts[0].Source.Stream.Realm, TSlot.Index);

        await using (var tx = await kv.BeginAsync(route, KvMode.ReadWrite, ct))
        {
            foreach (var probe in probes)
            {
                await tx.PutAsync(probe.ToByteArray(), Applied, ct);
            }

            await tx.CommitAsync(KvDurability.Buffered, ct);
        }

        counters.EffectsCommitted(probes.Length);

        foreach (var probe in probes)
            observations.Handled(probe);

        return Result.Success;
    }
}

/// <summary>Registers one slot's closed projector or reactor, installing its dispatch once per process.</summary>
static class ScaleRegistrar
{
    static readonly Lock Gate = new();
    static readonly HashSet<Type> Installed = [];

    internal static void Projector<TSlot>(PortiaBuilder portia, string name)
        where TSlot : IScaleSlot
    {
        Install(typeof(ScaleProjector<TSlot>), ScaleProjector<TSlot>.RegisterDispatch);
        var pattern = EventStreamPattern.ForTenant(ScaleShape.Current.Area(TSlot.Index));
        _ = portia.Services.AddScoped<IScaleProjection<TSlot>>(services =>
            new ScaleProjection<TSlot>(services.GetRequiredService<IKvClient>(), services.GetRequiredService<ScaleCounters>(), name));
        _ = portia.AddProjector<ScaleProjector<TSlot>, IScaleProjection<TSlot>>(new CheckpointIdentity(name, pattern));
    }

    internal static void Reactor<TSlot>(PortiaBuilder portia, string name)
        where TSlot : IScaleSlot
    {
        Install(typeof(ScaleReactor<TSlot>), ScaleReactor<TSlot>.RegisterDispatch);
        _ = portia.AddReactor<ScaleReactor<TSlot>>(name,
            EventStreamPattern.ForTenant(ScaleShape.Current.Area(TSlot.Index)));
    }

    internal static void CommandReactor<TSlot>(PortiaBuilder portia, string name)
        where TSlot : IScaleSlot
    {
        Install(typeof(ScaleCommandReactor<TSlot>), ScaleCommandReactor<TSlot>.RegisterDispatch);
        _ = portia.AddReactor<ScaleCommandReactor<TSlot>>(name,
            EventStreamPattern.ForTenant(ScaleShape.Current.Area(TSlot.Index)));
    }

    static void Install(Type type, Action register)
    {
        lock (Gate)
        {
            if (Installed.Add(type))
                register();
        }
    }
}

/// <summary>One worker process hosting every per-tenant workload of a shape.</summary>
sealed class ScaleHost : IAsyncDisposable
{
    static readonly MethodInfo AddProjector = typeof(ScaleRegistrar).GetMethod(nameof(ScaleRegistrar.Projector),
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    static readonly MethodInfo AddReactor = typeof(ScaleRegistrar).GetMethod(nameof(ScaleRegistrar.Reactor),
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    static readonly MethodInfo AddCommandReactor = typeof(ScaleRegistrar).GetMethod(nameof(ScaleRegistrar.CommandReactor),
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    readonly IHost _host;

    internal ScaleHost(
        FitzClient client,
        ScaleShape shape,
        ScaleObservations observations,
        ScaleCounters counters,
        ILoggerProvider exceptions,
        TimeSpan? leaseTtl = null,
        bool operations = false,
        FitzClient? coordination = null,
        int? worker = null,
        ScaleInstallation? installation = null
    )
    {
        ScaleShape.Current = shape;
        var api = installation is null ? null : WebApplication.CreateBuilder();
        IHostApplicationBuilder builder = api is not null ? api : Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.AddProvider(exceptions);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var services = builder.Services;
        services.AddSingleton(observations);
        services.AddSingleton(counters);
        services.AddSingleton(CommandTimings);
        services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(
            Enumerable.Range(0, shape.Tenants).Select(index => new TenantId(shape.Tenant(index)))));
        services.AddSingleton<IKvClient>(client.Kv);

        if (installation?.ReadMode is InstallationReadMode.Full or InstallationReadMode.Filtered)
            InstallationReads = new InstallationStreamReads(client.Stream);

        var eventStore = CreateEventStore(client, InstallationReads);
        services.AddSingleton<IEventStore>(eventStore);

        if (installation?.ReadMode == InstallationReadMode.Full)
            services.AddSingleton<IDomainEventReader>(new InstallationFullReader(eventStore));

        var portia = services.AddPortia().AddFitz(client, fitz => fitz.DisableRequestWorkers()
            .UseCoordinationWhen(coordination)
            .UseFleet(new FleetRunOptions
            {
                MembershipSelector = shape.MembershipSelector,
                WorkerId = worker is { } index ? ScaleShape.WorkerId(index) : null,
                LeaseTtl = leaseTtl ?? TimeSpan.FromSeconds(30)
            })
            .UseReactorCheckpoints(operations, shape));

        for (var slot = 0; slot < shape.Projectors; slot++)
        {
            var type = ScaleSlot<D0, D0, D0>.For(slot);
            _ = AddProjector.MakeGenericMethod(type).Invoke(null, [portia, $"scale-projector-{slot}"]);
        }

        for (var slot = 0; slot < shape.Reactors; slot++)
        {
            var type = ScaleSlot<D0, D0, D0>.For(slot);
            var register = slot < installation?.CommandReactors ? AddCommandReactor : AddReactor;
            _ = register.MakeGenericMethod(type).Invoke(null, [portia, $"scale-reactor-{slot}"]);
        }

        if (api is not null && installation is not null)
        {
            services.AddSingleton(installation);
            _ = portia.AddRequestHandler<ScaleInstallationStatusHandler>()
                .AddBootstrap<ScaleInstallationBootstrap>("install-baseline").AddHttp();

            if (installation.CommandReactors > 0)
                _ = portia.AddRequestHandler<ScaleSettleFactHandler>();

            if (installation.MaximumConcurrentPasses is { } passes)
                _ = portia.AddWorkers(options => options.MaxConcurrentPasses = passes);
            else
                _ = portia.AddWorkers();

            _ = api.WebHost.UseUrls("http://127.0.0.1:0");
            var app = api.Build();

            for (var route = 0; route < installation.ApiRoutes; route++)
                _ = app.MapGroup($"/installation/{route}").MapPortiaGet<ScaleInstallationStatus, int>("/status");

            ApiRouteCount = ((IEndpointRouteBuilder)app).DataSources.Sum(source => source.Endpoints.Count);
            _host = app;
        }
        else
        {
            _ = portia.AddWorkers();
            _host = ((HostApplicationBuilder)builder).Build();
        }
    }

    internal static FitzEventStore CreateEventStore(FitzClient client, InstallationStreamReads? measuredReads = null)
    {
        var catalog = new DomainEventTypeCatalog().Register<ScaleBenchmarkEvent>(1, "benchmark.scale_event")
            .Register<ScaleFactSettled>(1, "benchmark.scale_fact_settled");

        if (measuredReads is not null)
            _ = catalog.Register<ScaleInstallationNoise>(1, "benchmark.scale_installation_noise");

        return new FitzEventStore((IStreamClient?)measuredReads ?? client.Stream,
            new JsonDomainEventSerializer(catalog, null, ScaleBenchmarkJsonContext.Default.Options));
    }

    internal InstallationStreamReads? InstallationReads { get; }

    internal int ApiRouteCount { get; }

    internal ScaleCommandTimings CommandTimings { get; } = new();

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
