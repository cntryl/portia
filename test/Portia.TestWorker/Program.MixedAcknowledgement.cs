using System;
using System.Diagnostics.Metrics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

static partial class Program
{
    static void AddCompletionGate(IServiceCollection services, IKvClient kv, bool beforeSave, string signal)
    {
        services.RemoveAll<IProjectionCheckpointStore>();
        services.AddSingleton<IProjectionCheckpointStore>(
            new CompletionGate(new FitzKvCheckpointStore(kv, Route, KvDurability.Sync), beforeSave, signal));
    }

    static async Task RunCompletionAsync(IHost host, FitzEventStore events, string signal, bool waitForRecovery)
    {
        var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var ready = 0L;
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.workload.ready")
                listener.EnableMeasurementEvents(instrument);
        };
        metrics.SetMeasurementEventCallback<long>((_, amount, _, _) => _ = Interlocked.Add(ref ready, amount));
        metrics.Start();
        var tail = new ProjectionCheckpoint(await events.GetTailCursorAsync(Pattern, stopping));
        var identity = new CheckpointIdentity(Processor, Pattern);
        var checkpoints = host.Services.GetRequiredService<IProjectionCheckpointStore>();
        await host.StartAsync(stopping);

        if (waitForRecovery)
        {
            await UntilAsync(async () => Volatile.Read(ref ready) == 1 &&
                await checkpoints.LoadAsync(identity, stopping) == tail);
            await WriteCompletionSignalAsync(signal, "ready", stopping);
        }

        await Task.Delay(Timeout.InfiniteTimeSpan, stopping);
    }

    static async Task WriteCompletionSignalAsync(string signal, string evidence, CancellationToken ct)
    {
        var pending = signal + ".pending";
        var version = typeof(PortiaBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        await File.WriteAllLinesAsync(pending, [evidence, version], ct);
        File.Move(pending, signal);
    }

    sealed class CompletionGate(IProjectionCheckpointStore store, bool beforeSave, string signal)
        : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore, IReactionCheckpointSourceStore
    {
        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            store.LoadAsync(identity, ct);

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
            store.SaveAsync(identity, checkpoint, ct);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        ) => SaveAndPauseAsync(() => ((IConditionalProjectionCheckpointStore)store).SaveAsync(identity, expected, checkpoint, ct), ct);

        public ValueTask<DomainEventPosition?> ReadCheckpointSourceAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        ) => ((IReactionCheckpointSourceStore)store).ReadCheckpointSourceAsync(identity, checkpoint, ct);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            DomainEventPosition source,
            CancellationToken ct
        ) => SaveAndPauseAsync(() => ((IReactionCheckpointSourceStore)store).SaveAsync(identity, expected, checkpoint, source, ct), ct);

        async ValueTask SaveAndPauseAsync(Func<ValueTask> save, CancellationToken ct)
        {
            if (!beforeSave)
                await save();

            await WriteCompletionSignalAsync(signal, beforeSave ? "saving" : "committed", ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }
}
