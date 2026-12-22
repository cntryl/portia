using System.Diagnostics;
using System.Text.Json;

namespace Cntryl.Portia;

public sealed partial class OperationalDurabilityIntegrationTests
{
    /// <summary>Filtered and unfiltered workers hand real Fitz progress to each other without reapplying work.</summary>
    [Theory(Skip = "Build the v0.24.10 worker and set PORTIA_MIXED_BASELINE_WORKER.", SkipUnless = nameof(HasBaselineWorker))]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldPreserveFilteredProgressGivenMixedVersionHandoffs(bool baselineFirst)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var baseline = Path.GetFullPath(Environment.GetEnvironmentVariable("PORTIA_MIXED_BASELINE_WORKER")!);
        var current = LocalWorkerAssembly();
        Assert.True(File.Exists(baseline), $"The baseline worker does not exist: {baseline}");
        Assert.NotEqual(current, baseline);
        var currentVersion = typeof(PortiaBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        await using var client = await ConnectAsync();
        var events = new FitzEventStore(client.Stream, FilteringFixture.Serializer());
        var aggregate = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(FilteringFixture.Realm, FilteringFixture.Area, aggregate.ToString());
        var history = new List<DomainEvent>();
        var stages = new List<FilteringStage>();

        // Act
        for (var index = 0; index < 3; index++)
        {
            var useBaseline = (index % 2 == 0) == baselineFirst;
            var phase = await AppendFilteringPhaseAsync(client, events, stream, aggregate, (ulong)history.Count, ct);
            history.AddRange(phase);
            var (worker, observation) = await RunFilteringWorkerAsync($"filter-handoff-{index}",
                useBaseline ? baseline : current, "handoff", "narrow", "filtered", ct);
            stages.Add(new FilteringStage(useBaseline, observation,
                await ReadFilteringSnapshotAsync(client, events, "handoff", expanded: false, ct), phase, [.. history]));
            await KillAsync(worker);
        }

        // Assert
        foreach (var (useBaseline, observation, snapshot, phase, stageHistory) in stages)
        {
            AssertFilteringResults(snapshot, stageHistory, expanded: false);
            var appended = Selected(phase, expanded: false);
            Assert.Equal(appended, observation.Projected);
            Assert.Equal(appended, observation.Reacted);
            Assert.Equal(0, observation.RejectedFilteredReads);

            if (useBaseline)
            {
                Assert.EndsWith("+" + BaselineRevision, observation.Version, StringComparison.Ordinal);
                Assert.Equal(0, observation.FilteredReads);
                Assert.Null(snapshot.ProjectionSource);
                Assert.Null(snapshot.ReactorSource);
            }
            else
            {
                Assert.Equal(currentVersion, observation.Version);
                Assert.True(observation.FilteredReads > 0);
                Assert.True(observation.AllFilteredPages > 0);
                AssertFilteringReceipt(snapshot, stream, stageHistory);
            }
        }
    }

    /// <summary>A new selection identity replays skipped history, with or without server filtering.</summary>
    [Fact]
    public async Task ShouldReplayPreviouslySkippedSourcesGivenAnExpandedHandlerSelection()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync();
        var events = new FitzEventStore(client.Stream, FilteringFixture.Serializer());
        var aggregate = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(FilteringFixture.Realm, FilteringFixture.Area, aggregate.ToString());
        var history = await AppendFilteringPhaseAsync(client, events, stream, aggregate, 0, ct);
        var current = LocalWorkerAssembly();
        var (narrowWorker, _) = await RunFilteringWorkerAsync("filter-narrow", current, "shared", "narrow", "filtered", ct);
        var narrow = await ReadFilteringSnapshotAsync(client, events, "shared", expanded: false, ct);
        await KillAsync(narrowWorker);

        // Act
        var (filteredWorker, filteredObservation) =
            await RunFilteringWorkerAsync("filter-expanded", current, "shared", "expanded", "filtered", ct);
        var filtered = await ReadFilteringSnapshotAsync(client, events, "shared", expanded: true, ct);
        await KillAsync(filteredWorker);
        var (fullWorker, fullObservation) =
            await RunFilteringWorkerAsync("filter-full", current, "full", "expanded", "full", ct);
        var full = await ReadFilteringSnapshotAsync(client, events, "full", expanded: true, ct);
        await KillAsync(fullWorker);
        var narrowAfter = await ReadFilteringSnapshotAsync(client, events, "shared", expanded: false, ct);

        // Assert
        AssertFilteringResults(narrow, history, expanded: false);
        AssertFilteringReceipt(narrow, stream, history);
        var replayed = Selected(history, expanded: true);
        Assert.NotEqual(Selected(history, expanded: false), replayed);
        Assert.Equal(replayed, filteredObservation.Projected);
        Assert.Equal(replayed, filteredObservation.Reacted);
        AssertFilteringResults(filtered, history, expanded: true);
        AssertFilteringReceipt(filtered, stream, history);
        Assert.True(filteredObservation.FilteredReads > 0);
        Assert.Equal(0, filteredObservation.RejectedFilteredReads);

        Assert.True(fullObservation.RejectedFilteredReads > 0);
        Assert.Equal(0, fullObservation.FilteredReads);
        AssertFilteringResults(full, history, expanded: true);
        Assert.Equal(filtered.Projection, full.Projection);
        Assert.Equal(filtered.Effects, full.Effects);
        Assert.Equal(filtered.ProjectorCheckpoint, full.ProjectorCheckpoint);
        Assert.Equal(filtered.ReactorCheckpoint, full.ReactorCheckpoint);
        Assert.Null(full.ProjectionSource);
        Assert.Null(full.ReactorSource);

        Assert.Equivalent(narrow, narrowAfter, strict: true);
    }

    // For the narrow selection and two positions per page, the last two pages are entirely filtered.
    static async Task<DomainEvent[]> AppendFilteringPhaseAsync(
        FitzClient client,
        FitzEventStore events,
        EventStreamAddress stream,
        Uuid aggregate,
        ulong priorVersion,
        CancellationToken ct
    )
    {
        DomainEvent[] phase =
        [
            new FilteringIgnored(1), new FilteringMatch(2), new FilteringMatch(3), new FilteringNote("interleaved"),
            new FilteringNote("all-filtered"), new FilteringIgnored(6), new FilteringIgnored(7),
            new FilteringNote("trailing")
        ];

        for (var index = 0; index < phase.Length; index++)
            _ = DomainEventSeed.Attach(phase[index], aggregate, priorVersion + (ulong)index + 1);

        // A custom serializer writes no filter tag, like history stored before events were tagged.
        var untagged = new FitzEventStore(client.Stream, new UntaggedFilteringSerializer(FilteringFixture.Serializer()));
        await events.AppendAsync(stream, priorVersion, [phase[0]], ct);
        await untagged.AppendAsync(stream, priorVersion + 1, [phase[1]], ct);
        await events.AppendAsync(stream, priorVersion + 2, phase[2..], ct);
        return phase;
    }

    async Task<(Process Worker, FilteringObservation Observation)> RunFilteringWorkerAsync(
        string mode,
        string assembly,
        string run,
        string selection,
        string reads,
        CancellationToken ct
    )
    {
        var worker = await StartWorkerAsync(mode, assembly, run, selection, reads);
        return (worker, JsonSerializer.Deserialize(await File.ReadAllTextAsync(Path.Combine(_directory, mode), ct),
            FilteringFixtureJson.Default.FilteringObservation)!);
    }

    static async Task<FilteringSnapshot> ReadFilteringSnapshotAsync(
        FitzClient client,
        FitzEventStore events,
        string run,
        bool expanded,
        CancellationToken ct
    )
    {
        var projection = new FilteringProjectionStore(client.Kv, run);
        var projectionIdentity = FilteringFixture.ProjectionIdentity(expanded);
        var reactor = new FitzKvCheckpointStore(client.Kv, FilteringFixture.ReactorRoute(run));
        var reactorIdentity = FilteringFixture.ReactorIdentity(expanded);
        var projectorState = await projection.ReadAsync(projectionIdentity, ct);
        var reactorState = await reactor.LoadAsync(reactorIdentity, ct);
        var projectionSource = await ((IFilteredProjectionCheckpointStore)projection)
            .ReadFilteredCheckpointAsync(new ProjectionBatchContext(projectionIdentity, projectorState.Checkpoint), ct);
        var reactorSource = await ((IReactionCheckpointSourceStore)reactor)
            .ReadCheckpointSourceAsync(reactorIdentity, reactorState, ct);
        var tail = await events.GetTailCursorAsync(FilteringFixture.Source, ct);
        var effects = new List<(string Source, Uuid Effect)>();
        var effectPattern = EventStreamPattern.ForPattern(FilteringFixture.Realm, FilteringFixture.Effects(run, expanded));

        await foreach (var record in events.ReadAsync(effectPattern, EventCursor.Start, ct))
            effects.Add((((FilteringEffect)record.Event).SourceId, record.Event.Metadata.EventId));

        return new FilteringSnapshot(projectorState.Checkpoint, reactorState, projectionSource, reactorSource,
            tail, projectorState.History, [.. effects]);
    }

    static string[] Selected(IEnumerable<DomainEvent> history, bool expanded) =>
    [
        .. history.Where(ev => ev is FilteringMatch || (expanded && ev is FilteringNote))
            .Select(ev => ev.Metadata.EventId.ToString())
    ];

    static void AssertFilteringResults(FilteringSnapshot snapshot, DomainEvent[] history, bool expanded)
    {
        Assert.Equal(snapshot.Tail, snapshot.ProjectorCheckpoint.Cursor);
        Assert.Equal(snapshot.Tail, snapshot.ReactorCheckpoint.Cursor);
        var reactor = FilteringFixture.Reactor(expanded);
        var identity = new ReactionEffectIdentity(reactor, new WorkloadIdentity(reactor));
        var selected = history.Where(ev => ev is FilteringMatch || (expanded && ev is FilteringNote)).ToArray();
        Assert.Equal(Selected(history, expanded), snapshot.Projection);
        Assert.Equal(selected.Select(ev => (ev.Metadata.EventId.ToString(),
            identity.Create(ev.Metadata.EventId, FilteringFixture.EffectName))), snapshot.Effects);
    }

    static void AssertFilteringReceipt(
        FilteringSnapshot snapshot,
        EventStreamAddress stream,
        DomainEvent[] history
    )
    {
        var tail = new DomainEventPosition(stream, (ulong)history.Length - 1, history[^1].Metadata.EventId);
        Assert.Equal(tail, snapshot.ProjectionSource);
        Assert.Equal(tail, snapshot.ReactorSource);
    }

    sealed record FilteringStage(
        bool Baseline,
        FilteringObservation Observation,
        FilteringSnapshot Snapshot,
        DomainEvent[] Phase,
        DomainEvent[] History
    );

    sealed record FilteringSnapshot(
        ProjectionCheckpoint ProjectorCheckpoint,
        ProjectionCheckpoint ReactorCheckpoint,
        DomainEventPosition? ProjectionSource,
        DomainEventPosition? ReactorSource,
        EventCursor Tail,
        string[] Projection,
        (string Source, Uuid Effect)[] Effects
    );

    sealed class UntaggedFilteringSerializer(IDomainEventSerializer inner) : IDomainEventSerializer
    {
        public ReadOnlyMemory<byte> Serialize(DomainEvent ev) => inner.Serialize(ev);

        public DomainEvent Deserialize(ReadOnlyMemory<byte> bytes) => inner.Deserialize(bytes);
    }
}
