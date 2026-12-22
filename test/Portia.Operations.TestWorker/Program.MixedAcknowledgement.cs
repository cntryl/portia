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
    static void AddCompletionGate(IServiceCollection services, IKvClient kv, bool journaled, string signal)
    {
        services.RemoveAll<IProjectionCheckpointStore>();
        services.AddSingleton(provider =>
        {
            IProjectionCheckpointStore store = journaled
                ? provider.GetRequiredService<FitzOperationalStore>()
                : new FitzKvCheckpointStore(kv, Route, KvDurability.Sync);
            return new CompletionGate(store, signal);
        });
        services.AddSingleton<IProjectionCheckpointStore>(provider => provider.GetRequiredService<CompletionGate>());

        if (journaled)
        {
            services.RemoveAll<IOperationalReactionCheckpointStore>();
            services.AddSingleton<IOperationalReactionCheckpointStore>(provider => provider.GetRequiredService<CompletionGate>());
        }
    }

    static async Task RunMixedCompletionAsync(IHost host, FitzEventStore events, string signal, bool waitForRecovery)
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
        var identity = new CheckpointIdentity(Target.Processor, Pattern);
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

    sealed class CompletionGate(IProjectionCheckpointStore store, string signal)
        : IOperationalReactionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            store.LoadAsync(identity, ct);

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
            store.SaveAsync(identity, checkpoint, ct);

        public async ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            await ((IConditionalProjectionCheckpointStore)store).SaveAsync(identity, expected, checkpoint, ct);
            await WaitBeforeAcknowledgingAsync(ct);
        }

        public async ValueTask<bool> CommitAsync(
            OperationalProcessorState replacement,
            long expectedRevision,
            Guid ownerSession,
            Guid attemptId,
            string? expectedCheckpoint,
            string? nextCheckpoint,
            CancellationToken ct = default
        )
        {
            var committed = await ((IOperationalReactionCheckpointStore)store).CommitAsync(replacement, expectedRevision,
                ownerSession, attemptId, expectedCheckpoint, nextCheckpoint, ct);

            if (committed)
                await WaitBeforeAcknowledgingAsync(ct);

            return committed;
        }

        async Task WaitBeforeAcknowledgingAsync(CancellationToken ct)
        {
            await WriteCompletionSignalAsync(signal, "completion committed", ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }
}
