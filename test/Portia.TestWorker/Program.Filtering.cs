using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

static partial class Program
{
    // Arguments: mode, signal, run, "narrow" or "expanded" selection, "filtered" or "full" reads.
    static async Task RunFilteringAsync(string[] args)
    {
        var (signal, run, expanded, rejectFilters) = (args[1], args[2], args[3] == "expanded", args[4] == "full");
        await using var client = new FitzClient(new ClientConfig(new Uri(
            Environment.GetEnvironmentVariable("FITZ_TEST_ENDPOINT")!)));
        await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(20)));
        var streams = new ObservingStreamClient(client.Stream, rejectFilters);
        var events = new FitzEventStore(streams, FilteringFixture.Serializer());
        var handled = new FilteringRecorder();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IEventStore>(events);
        builder.Services.AddSingleton(handled);
        builder.Services.AddSingleton(new FilteringEffects(events, FilteringFixture.Effects(run, expanded)));
        builder.Services.AddScoped<IFilteringProjection>(_ => new FilteringProjectionStore(client.Kv, run));
        var application = builder.Services.AddPortia().AddFitz(client, fitz => _ = fitz.DisableRequestWorkers()
            .UseFleet(new FleetRunOptions { MembershipSelector = "lease://qualification/portia-members/*" })
            .UseKvCheckpoints(FilteringFixture.ReactorRoute(run), KvDurability.Sync));
        var identity = FilteringFixture.ProjectionIdentity(expanded);
        var reactor = FilteringFixture.Reactor(expanded);

        // Two positions per page leave whole pages without a selected event.
        static void Configure(WorkloadOptions options)
        {
            options.PollInterval = TimeSpan.FromMilliseconds(20);
            options.Processing = new ProjectionRunOptions { MaxBatchSize = 2, CheckpointSkippedEvents = true };
        }

        if (expanded)
        {
            application.AddReactor<ExpandedFilteringReactor>(reactor, FilteringFixture.Source, Configure)
                .AddProjector<ExpandedFilteringProjector, IFilteringProjection>(identity, Configure).AddWorkers();
        }
        else
        {
            application.AddReactor<NarrowFilteringReactor>(reactor, FilteringFixture.Source, Configure)
                .AddProjector<NarrowFilteringProjector, IFilteringProjection>(identity, Configure).AddWorkers();
        }

        using var host = builder.Build();
        var tail = await events.GetTailCursorAsync(FilteringFixture.Source);
        var reactorCheckpoints = host.Services.GetRequiredService<IProjectionCheckpointStore>();
        var projection = new FilteringProjectionStore(client.Kv, run);
        await host.StartAsync();
        await UntilAsync(async () =>
            (await reactorCheckpoints.LoadAsync(FilteringFixture.ReactorIdentity(expanded))).Cursor == tail &&
            (await projection.LoadCheckpointAsync(identity)).Cursor == tail);
        var observation = new FilteringObservation(
            typeof(PortiaBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
            [.. handled.Projected], [.. handled.Reacted], streams.FilteredReads, streams.AllFilteredPages,
            streams.RejectedFilteredReads);
        await File.WriteAllTextAsync(signal + ".pending",
            JsonSerializer.Serialize(observation, FilteringFixtureJson.Default.FilteringObservation));
        File.Move(signal + ".pending", signal);
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }

    internal sealed class FilteringRecorder
    {
        internal ConcurrentQueue<string> Projected { get; } = [];
        internal ConcurrentQueue<string> Reacted { get; } = [];
    }

    internal sealed class FilteringEffects(IEventStore events, string area)
    {
        internal async ValueTask<Result> ApplyAsync<T>(IReactorContext<T> context, CancellationToken ct)
            where T : DomainEvent
        {
            var id = context.CreateEffectId(FilteringFixture.EffectName);
            var stream = new EventStreamAddress(FilteringFixture.Realm, area, id.ToString());

            await foreach (var _ in events.ReadAsync(stream, 0, ct))
                return Result.Success;

            var effect = new FilteringEffect(context.Trigger.Metadata.EventId.ToString());
            effect.AttachMetadata(new DomainEventMetadata(id, id, 1, context.StartedAt));
            await events.AppendAsync(stream, 0, [effect], ct);
            return Result.Success;
        }
    }

    internal sealed class NarrowFilteringProjector(IFilteringProjection projection, FilteringRecorder handled)
        : IProjectorHandler<FilteringMatch>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<FilteringMatch> context, CancellationToken ct)
        {
            handled.Projected.Enqueue(context.Trigger.Metadata.EventId.ToString());
            return projection.WriteAsync(context.Trigger, ct);
        }
    }

    internal sealed class ExpandedFilteringProjector(IFilteringProjection projection, FilteringRecorder handled)
        : IProjectorHandler<FilteringMatch>, IProjectorHandler<FilteringNote>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<FilteringMatch> context, CancellationToken ct) =>
            WriteAsync(context.Trigger, ct);

        public ValueTask<Result> HandleAsync(IProjectorContext<FilteringNote> context, CancellationToken ct) =>
            WriteAsync(context.Trigger, ct);

        ValueTask<Result> WriteAsync(DomainEvent ev, CancellationToken ct)
        {
            handled.Projected.Enqueue(ev.Metadata.EventId.ToString());
            return projection.WriteAsync(ev, ct);
        }
    }

    internal sealed class NarrowFilteringReactor(FilteringEffects effects, FilteringRecorder handled)
        : IReactorHandler<FilteringMatch>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<FilteringMatch> context, CancellationToken ct)
        {
            handled.Reacted.Enqueue(context.Trigger.Metadata.EventId.ToString());
            return effects.ApplyAsync(context, ct);
        }
    }

    internal sealed class ExpandedFilteringReactor(FilteringEffects effects, FilteringRecorder handled)
        : IReactorHandler<FilteringMatch>, IReactorHandler<FilteringNote>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<FilteringMatch> context, CancellationToken ct) =>
            ApplyAsync(context, ct);

        public ValueTask<Result> HandleAsync(IReactorContext<FilteringNote> context, CancellationToken ct) =>
            ApplyAsync(context, ct);

        ValueTask<Result> ApplyAsync<T>(IReactorContext<T> context, CancellationToken ct) where T : DomainEvent
        {
            handled.Reacted.Enqueue(context.Trigger.Metadata.EventId.ToString());
            return effects.ApplyAsync(context, ct);
        }
    }

    // The broker fixture seen from the wire: counts server-filtered reads, or refuses them the way a broker
    // without the filter version does, which is what sends Portia to a full read.
    sealed class ObservingStreamClient(IStreamClient inner, bool rejectFilters) : IStreamClient
    {
        const uint StreamFilterUnsupportedVersion = 2055;

        int _allFilteredPages;
        int _filteredReads;
        int _rejectedFilteredReads;

        internal int AllFilteredPages => Volatile.Read(ref _allFilteredPages);
        internal int FilteredReads => Volatile.Read(ref _filteredReads);
        internal int RejectedFilteredReads => Volatile.Read(ref _rejectedFilteredReads);

        public async IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            var filtered = options?.Filter is not null;

            if (filtered && rejectFilters)
            {
                _ = Interlocked.Increment(ref _rejectedFilteredReads);
                throw new StreamException("The qualification fixture refuses server filtering.",
                    "UNSUPPORTED", null, StreamFilterUnsupportedVersion);
            }

            await foreach (var batch in inner.ReadAsync(route, startOffset, mode, options, ct))
            {
                if (filtered)
                {
                    _ = Interlocked.Increment(ref _filteredReads);

                    if (batch.Items.Count > 0 && batch.Items.All(item => item.Kind != StreamReadItemKind.Event))
                        _ = Interlocked.Increment(ref _allFilteredPages);
                }

                yield return batch;
            }
        }

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            inner.MetadataAsync(route, ct);

        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        ) => inner.BeginAsync(route, ingestMetadata, ct);

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) =>
            inner.PeekAsync(route, ct);

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            inner.SubscribeAsync(pattern, ct);
    }
}
