using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Cassie.Commands;
using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Isolated process hosted by ConstrainedFleetIntegrationTests.
static partial class Program
{
    const string FleetRealm = "qualification";
    const string Signals = "/signals";
    static readonly EventStreamPattern FleetSource = EventStreamPattern.ForPattern(FleetRealm, "source");

    static async Task RunFleetAsync(string worker)
    {
        var gates = new FleetSignals();
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == PortiaTelemetry.SourceName &&
                instrument.Name is "portia.fleet.lease.event" or "portia.fleet.lease.active" or "portia.workload.ready"
                    or "portia.schedule.firing.count")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        metrics.SetMeasurementEventCallback<long>((instrument, amount, tags, _) =>
        {
            switch (instrument.Name)
            {
                case "portia.fleet.lease.event" when Outcome(tags, "granted"):
                    _ = Interlocked.Add(ref gates.Grants, amount);
                    break;
                case "portia.fleet.lease.event" when Outcome(tags, "released"):
                    _ = Interlocked.Add(ref gates.LeaseReleases, amount);
                    break;
                case "portia.fleet.lease.event" when Outcome(tags, "lost"):
                    _ = Interlocked.Add(ref gates.LeaseLosses, amount);
                    break;
                case "portia.fleet.lease.active":
                    _ = Interlocked.Add(ref gates.Active, amount);
                    break;
                case "portia.workload.ready":
                    _ = Interlocked.Add(ref gates.Ready, amount);

                    if (amount > 0)
                        _ = Interlocked.Increment(ref gates.ReadyStarts);

                    break;
                case "portia.schedule.firing.count" when Outcome(tags, "completed"):
                    _ = Interlocked.Add(ref gates.CompletedSchedules, amount);
                    break;
                case "portia.schedule.firing.count" when Outcome(tags, "skipped"):
                    _ = Interlocked.Add(ref gates.SkippedSchedules, amount);
                    break;
                case "portia.schedule.firing.count" when Outcome(tags, "lost"):
                    _ = Interlocked.Add(ref gates.LostSchedules, amount);
                    break;
            }
        });
        metrics.Start();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.AddFilter("Cntryl.Portia", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Extensions.Diagnostics.HealthChecks", LogLevel.Critical);
        builder.Services.AddPortiaProbes();
        builder.Services.AddSingleton(gates);
        builder.Services.AddScoped<IRequestActorValidator, FleetRequestActor>();
        builder.Services.AddScoped<IScheduledRequestActorValidator, FleetScheduleActor>();
        builder.Services.AddSingleton<IDomainEventSerializer>(new JsonDomainEventSerializer(new DomainEventTypeCatalog()
            .Register<Changed>(1, "portia.durability.changed"), [], DurabilityJsonContext.Default.Options));
        builder.Services.AddScoped(provider =>
        {
            var name = provider.GetRequiredService<WorkloadContext>().Identity.Name;
            return new FleetProjectionStore(provider.GetRequiredService<CassieProjectionDatabase>(), name);
        });
        builder.Services.AddScoped<IFleetProjection>(provider => provider.GetRequiredService<FleetProjectionStore>());

        var application = builder.Services.AddPortia()
            .AddCassie("Host=cassie;Port=5432;Database=postgres;Username=root;Password=portia-cassie-test;SSL Mode=Disable")
            .AddFitz(new ClientConfig(new Uri("ws://fitz:4090/ws")), fitz => fitz.UseFleet(new FleetRunOptions
            {
                MembershipSelector = "lease://qualification/members/*",
                WorkerId = worker
            }).UseKvCheckpoints(Route))
            .AddRequestHandler<FleetTickHandler>()
            .AddRequestSchedule(new FleetTick(), new RequestScheduleSpec("* * * * *"),
                RequestRouteValues.None, RequestActor.CreateSystem("qualification-scheduler"))
            .AddBootstrap<FleetBootstrap>("bootstrap", WorkloadScope.Global,
                options => options.AddPrerequisite<FleetPrerequisite>());

        AddFleetGroup<byte>(application, 0);
        AddFleetGroup<sbyte>(application, 8);
        AddFleetGroup<short>(application, 16);
        AddFleetGroup<ushort>(application, 24);
        AddFleetGroup<int>(application, 32);
        AddFleetGroup<uint>(application, 40);
        AddFleetGroup<long>(application, 48);
        AddFleetGroup<ulong>(application, 56);
        AddFleetGroup<float>(application, 64);
        AddFleetGroup<double>(application, 72);

        _ = application.AddWorkers();
        using var host = builder.Build();
        await host.StartAsync();
        var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var sampler = host.Services.GetRequiredService<IWorkerHostPressureSampler>();
        var probes = host.Services.GetRequiredService<PortiaProbes>();
        var pressure = new List<nint>();
        using var cpuStop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var burnCpu = Task.Factory.StartNew(() => ConsumeCpu(cpuStop.Token), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var sample = sampler.Sample();

                const int mib = 1024 * 1024;
                var headroom = PressureHeadroom(sample.MemoryLimitBytes);

                if (headroom is { } target && sample.MemoryLimitBytes == 512L * mib)
                {
                    var available = sample.AvailableMemoryBytes;

                    if (available > target + mib)
                    {
                        var bytes = (int)Math.Min(8L * mib, available - target);
                        var block = Marshal.AllocHGlobal(bytes);
                        pressure.Add(block);

                        for (var offset = 0; offset < bytes; offset += 4096)
                            Marshal.WriteByte(block, offset, 1);
                    }
                }
                else if (pressure.Count > 0 && !File.Exists(Path.Combine(Signals, "hold-memory")))
                {
                    ReleasePressure();
                }

                var readiness = await probes.CheckAsync(PortiaProbeKind.Readiness, stopping);
                var runtime = readiness.Entries["portia_worker_runtime"].Data;
                var reason = (string)runtime["worker_admission_reason"];
                var observation = new FleetObservation(true,
                    Interlocked.Read(ref gates.Grants), Interlocked.Read(ref gates.Active),
                    Interlocked.Read(ref gates.Ready), Interlocked.Read(ref gates.ReadyStarts),
                    Interlocked.Read(ref gates.Bootstraps), Interlocked.Read(ref gates.CompletedSchedules),
                    Interlocked.Read(ref gates.SkippedSchedules), Interlocked.Read(ref gates.LostSchedules),
                    sample.MemoryPressure, sample.MemoryLimitBytes, sample.MemoryLimitBytes - sample.AvailableMemoryBytes,
                    (int)runtime["worker_admission_target"], (int)runtime["worker_admission_maximum"],
                    reason.StartsWith("host_memory", StringComparison.Ordinal),
                    (int)runtime["bootstrap_incomplete"],
                    Interlocked.Read(ref gates.LeaseReleases), Interlocked.Read(ref gates.LeaseLosses), reason,
                    ReadCgroupMemory("memory.peak"), ReadCgroupOom());
                var signal = Path.Combine(Signals, worker);
                await File.WriteAllBytesAsync(signal + ".new",
                    JsonSerializer.SerializeToUtf8Bytes(observation, FleetObservationJson.Default.FleetObservation), stopping);
                File.Move(signal + ".new", signal, overwrite: true);
                await Task.Delay(TimeSpan.FromMilliseconds(250), stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        finally
        {
            ReleasePressure();
            await cpuStop.CancelAsync();
            await burnCpu;
        }

        await host.StopAsync();

        void ReleasePressure()
        {
            foreach (var block in pressure)
                Marshal.FreeHGlobal(block);

            pressure.Clear();
        }

        static bool Outcome(ReadOnlySpan<System.Collections.Generic.KeyValuePair<string, object?>> tags, string value)
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "portia.outcome" && Equals(tag.Value, value))
                    return true;
            }

            return false;
        }
    }

    static long? PressureHeadroom(long limit)
    {
        const long mib = 1024 * 1024;

        if (File.Exists(Path.Combine(Signals, "emergency-memory")))
            return 7 * mib;

        if (File.Exists(Path.Combine(Signals, "serial-memory")))
            return 20 * mib;

        return File.Exists(Path.Combine(Signals, "pressure")) ? limit / 6 : null;
    }

    static long ReadCgroupMemory(string counter) => long.TryParse(File.ReadAllText(Path.Combine("/sys/fs/cgroup", counter)),
        CultureInfo.InvariantCulture, out var value) ? value : throw new InvalidDataException($"Invalid cgroup counter {counter}.");

    static long ReadCgroupOom()
    {
        foreach (var line in File.ReadLines("/sys/fs/cgroup/memory.events"))
        {
            if (line.StartsWith("oom ", StringComparison.Ordinal))
                return long.Parse(line.AsSpan(4), CultureInfo.InvariantCulture);
        }

        throw new InvalidDataException("The cgroup oom counter is missing.");
    }

    static void ConsumeCpu(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (File.Exists(Path.Combine(Signals, "cpu")))
                Thread.SpinWait(1_000_000);
            else
                _ = ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(250));
        }
    }

    // Distinct closed types model independently registered application components at scale.
    static void AddFleetGroup<TGroup>(PortiaBuilder application, int offset)
    {
        AddFleetProcessors<(TGroup, byte)>(application, offset);
        AddFleetProcessors<(TGroup, sbyte)>(application, offset + 1);
        AddFleetProcessors<(TGroup, short)>(application, offset + 2);
        AddFleetProcessors<(TGroup, ushort)>(application, offset + 3);
        AddFleetProcessors<(TGroup, int)>(application, offset + 4);
        AddFleetProcessors<(TGroup, uint)>(application, offset + 5);
        AddFleetProcessors<(TGroup, long)>(application, offset + 6);
        AddFleetProcessors<(TGroup, ulong)>(application, offset + 7);
    }

    static void AddFleetProcessors<T>(PortiaBuilder application, int index)
    {
        ProjectorDispatch<FleetProjector<T>>.Register(static async (handler, batch, context, ct) =>
        {
            foreach (var item in batch)
            {
                var result = await handler.HandleAsync(new ProjectorContext<Changed>((Changed)item.Event, item, context), ct);

                if (!result.IsSuccess)
                    return result;
            }

            return Result.Success;
        });
        var model = "model" + index.ToString(CultureInfo.InvariantCulture);
        _ = application.AddProjector<FleetProjector<T>, IFleetProjection>(CheckpointIdentity.ForVersion(model, FleetSource, 1));
        AddFleetReactor<(T, bool)>(application, index);
        AddFleetReactor<(T, char)>(application, index + 80);
    }

    static void AddFleetReactor<T>(PortiaBuilder application, int index)
    {
        ReactorDispatch<FleetReactor<T>>.Register(static async (handler, batch, ct) =>
        {
            foreach (var item in batch)
            {
                var record = item.Source;
                var result = await handler.HandleAsync(new ReactorContext<Changed>((Changed)record.Event, record, item), ct);

                if (!result.IsSuccess)
                    return result;
            }

            return Result.Success;
        }, false);
        _ = application.AddReactor<FleetReactor<T>>("reaction" + index.ToString(CultureInfo.InvariantCulture), FleetSource);
    }

    internal sealed class FleetSignals
    {
        internal long Grants;
        internal long Active;
        internal long Ready;
        internal long ReadyStarts;
        internal long Bootstraps;
        internal long CompletedSchedules;
        internal long SkippedSchedules;
        internal long LostSchedules;
        internal long LeaseReleases;
        internal long LeaseLosses;
    }

    internal sealed class FleetPrerequisite : IBootstrapPrerequisite
    {
        public ValueTask<BootstrapPrerequisiteResult> CheckAsync(CancellationToken ct) => ValueTask.FromResult(
            File.Exists(Path.Combine(Signals, "dependency"))
                ? BootstrapPrerequisiteResult.Ready
                : BootstrapPrerequisiteResult.Pending("awaiting_dependency"));
    }

    internal sealed class FleetBootstrap(IEventStore events, FleetSignals signals) : IBootstrapHandler
    {
        public async ValueTask<Result> HandleAsync(CancellationToken ct)
        {
            var id = Uuid.CreateVersion4();
            var address = new EventStreamAddress(FleetRealm, "bootstrap", "once");

            await foreach (var _ in events.ReadAsync(address, 0, ct))
                return Result.Success;

            var done = new Changed(1);
            done.AttachMetadata(new DomainEventMetadata(id, id, 1, DateTimeOffset.UtcNow));
            await events.AppendAsync(address, 0, [done], ct);
            _ = Interlocked.Increment(ref signals.Bootstraps);
            return Result.Success;
        }
    }

    internal interface IFleetProjection
    {
        ValueTask UpdateAsync(int value, CancellationToken ct);
    }

    internal sealed class FleetProjectionStore(CassieProjectionDatabase database, string table)
        : CassieProjectionStore(database, CheckpointIdentity.ForVersion(table, FleetSource, 1), 1, [table],
            (schema, ct) => PrepareAsync(schema, table, ct)), IFleetProjection
    {
        public async ValueTask UpdateAsync(int value, CancellationToken ct)
        {
            await using var command = CreateCommand($"UPDATE {table} SET value = value + @amount WHERE id = 1");
            _ = command.Parameters.Add(new CassieParameter { ParameterName = "amount", Value = (long)value });
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        static async ValueTask PrepareAsync(CassieProjectionSchema schema, string table, CancellationToken ct)
        {
            await using var create = schema.CreateCommand($"CREATE TABLE {table} (id INT PRIMARY KEY, value BIGINT NOT NULL)");
            _ = await create.ExecuteNonQueryAsync(ct);
            await using var seed = schema.CreateCommand($"INSERT INTO {table} (id, value) VALUES (1, 0)");
            _ = await seed.ExecuteNonQueryAsync(ct);
        }
    }

    internal sealed class FleetProjector<T>(IFleetProjection store) : IProjector
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<Changed> context, CancellationToken ct)
        {
            await store.UpdateAsync(context.Trigger.Value, ct);
            return Result.Success;
        }
    }

    internal sealed class FleetReactor<T>(IEventStore events, WorkloadContext workload) : IReactor
    {
        public async ValueTask<Result> HandleAsync(IReactorContext<Changed> context, CancellationToken ct)
        {
            if (await HoldAsync(workload.Identity.Name))
                ct = CancellationToken.None;

            var effect = context.CreateEffectId("qualification");
            var stream = new EventStreamAddress(FleetRealm, "effects", effect.ToString());

            await foreach (var _ in events.ReadAsync(stream, 0, ct))
                return Result.Success;

            var processed = new Changed(context.Trigger.Value);
            processed.AttachMetadata(new DomainEventMetadata(effect, effect, 1, context.StartedAt));
            await events.AppendAsync(stream, 0, [processed], ct);
            return Result.Success;
        }
    }

    // Models work that cannot be interrupted: the named reactor finishes it whether or not the worker is stopping.
    static async Task<bool> HoldAsync(string reactor)
    {
        var hold = Path.Combine(Signals, "hold-" + reactor);

        if (!File.Exists(hold))
            return false;

        await File.WriteAllTextAsync(Path.Combine(Signals, "holding"), reactor);

        while (File.Exists(hold))
            await Task.Delay(TimeSpan.FromMilliseconds(100));

        return true;
    }

    [RequestRoute("qualification", "work", "tick", "run")]
    [Discriminator("qualification.tick")]
    internal sealed record FleetTick : IRequest, ISchedulable;

    internal sealed class FleetTickHandler : IRequestHandler<FleetTick>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<FleetTick> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class FleetScheduleActor : IScheduledRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(
            string route,
            string subject,
            string issuer,
            CancellationToken ct = default
        ) => ValueTask.FromResult(Result<ClaimsPrincipal>.Success(RequestActor.CreateSystem(subject, issuer)));
    }

    internal sealed class FleetRequestActor : IRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string? token, CancellationToken ct = default) =>
            ValueTask.FromResult(Result<ClaimsPrincipal>.Failure(RequestError.Unauthorized("No caller token is accepted.")));
    }
}
