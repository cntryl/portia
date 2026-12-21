namespace Cntryl.Portia;

/// <summary>Verifies the transaction shape of the scale fixture's reactor effects.</summary>
public sealed class PatternScaleEffectBatchTests
{
    static PatternScaleEffectBatchTests() => ScaleReactor<TestSlot>.RegisterDispatch();

    /// <summary>Ten ready events produce one buffered effect commit and one buffered checkpoint commit.</summary>
    [Fact]
    public async Task ShouldCommitOneEffectBatchAndCheckpointGivenTenReadyEvents()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var trial = await PrepareAsync(ct);

        // Act
        var checkpoint = await trial.RunAsync(ct);

        // Assert
        var effect = Assert.Single(trial.EffectKv.Transactions);
        Assert.Equal(ScaleShape.EffectRoute("install", TestSlot.Index), effect.Route);
        Assert.Equal(KvDurability.Buffered, effect.Durability);
        Assert.Equal(1, effect.Commits);
        Assert.All(trial.Probes, probe => Assert.Equal("applied"u8.ToArray(), trial.EffectKv.Read(probe.ToByteArray())));
        var progress = Assert.Single(trial.CheckpointKv.Transactions);
        Assert.Equal(KvDurability.Buffered, progress.Durability);
        Assert.Equal(1, progress.Commits);
        Assert.Equal(trial.Tail, checkpoint.Cursor);
        Assert.Equal(10, trial.Counters.Handled);
        Assert.Equal(1, trial.Counters.EffectBatches);
    }

    /// <summary>After a lost effect commit response, retry overwrites the same keys and saves progress once.</summary>
    [Fact]
    public async Task ShouldReplayTheSameKeysGivenLostEffectCommitResponse()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var trial = await PrepareAsync(ct);
        var lost = new IOException("Effect commit response was lost.");
        trial.EffectKv.CommitAcknowledgementFailure = lost;

        // Act
        var error = await Record.ExceptionAsync(() => trial.RunAsync(ct).AsTask());
        var checkpointsBeforeRetry = trial.CheckpointKv.Transactions.Count;
        var effectCountBeforeRetry = trial.EffectKv.Committed.Count;
        trial.EffectKv.CommitAcknowledgementFailure = null;
        var checkpoint = await trial.RunAsync(ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Same(lost, failure.InnerException);
        Assert.Equal(0, checkpointsBeforeRetry);
        Assert.Equal(trial.Probes.Length, effectCountBeforeRetry);
        Assert.Equal(effectCountBeforeRetry, trial.EffectKv.Committed.Count);
        Assert.Equal(trial.Tail, checkpoint.Cursor);
        Assert.Equal(1, Assert.Single(trial.CheckpointKv.Transactions).Commits);
    }

    static async Task<Trial> PrepareAsync(CancellationToken ct)
    {
        var events = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("install", "roles");
        var id = Uuid.CreateVersion4();
        var probes = Enumerable.Range(1, 10).Select(index => new Guid(index, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)).ToArray();
        var source = new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString());
        await events.AppendAsync(source, 0, probes.Select((probe, index) =>
            DomainEventSeed.Attach(new ScaleBenchmarkEvent(probe), id, (ulong)index + 1)).ToArray(), ct);
        var tail = await events.GetTailCursorAsync(pattern, ct);
        var effectKv = new FakeKvClient();
        var checkpointKv = new FakeKvClient();
        var checkpoints = new FitzKvCheckpointStore(checkpointKv, "kv://install/roles/checkpoints");
        var counters = new ScaleCounters();
        var handler = new ScaleReactor<TestSlot>(new ScaleObservations(), counters, effectKv);
        var reactor = TestProcessors.Reactor(handler, checkpoints, pattern, "role-effects");
        return new Trial(new ReactorRunner(events), reactor, effectKv, checkpointKv, counters, probes, tail);
    }

    sealed record Trial(
        ReactorRunner Runner,
        Reactor Reactor,
        FakeKvClient EffectKv,
        FakeKvClient CheckpointKv,
        ScaleCounters Counters,
        Guid[] Probes,
        EventCursor Tail
    )
    {
        public ValueTask<ProjectionCheckpoint> RunAsync(CancellationToken ct) =>
            Runner.RunAsync(Reactor, ProjectionCheckpoint.Start, ct: ct);
    }

    sealed class TestSlot : IScaleSlot
    {
        public static int Index => 0;
    }
}
