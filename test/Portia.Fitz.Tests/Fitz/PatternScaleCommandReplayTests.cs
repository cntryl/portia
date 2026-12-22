namespace Cntryl.Portia;

/// <summary>Replays the scale fixture's command reactor after its checkpoint commit fails.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class PatternScaleCommandReplayTests(FitzBrokerFixture broker)
{
    static PatternScaleCommandReplayTests() => ScaleCommandReactor<TestSlot>.RegisterDispatch();

    /// <summary>The replayed commands find their committed outcomes and progress advances once.</summary>
    [Fact]
    public async Task ShouldCommitOneOutcomePerOperationGivenFailedCheckpointAfterCommands()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var shape = new ScaleShape($"probe-{Guid.NewGuid():N}"[..20], 0, 1, 1, 1);
        var events = ScaleHost.CreateEventStore(client);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IEventStore>(events);
        _ = services.AddPortia().AddRequestHandler<ScaleSettleFactHandler>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var pattern = EventStreamPattern.ForPattern(shape.Tenant(0), shape.Area(0));
        var identity = new CheckpointIdentity("scale-reactor-0", pattern);
        var checkpoints = new FailingCheckpointStore(new FitzKvCheckpointStore(client.Kv, shape.CheckpointRoute));
        var timings = new ScaleCommandTimings();
        var handler = new ScaleCommandReactor<TestSlot>(scope.ServiceProvider.GetRequiredService<IRequestBus>(),
            timings, new ScaleObservations(), new ScaleCounters());
        var reactor = TestProcessors.Reactor(handler, checkpoints, pattern, identity.ComponentName);
        var runner = new ReactorRunner(events);
        var installation = new ScaleInstallation(shape, 5, 0, CommandReactors: 1);
        var durability = new PatternScaleDurability(client, shape, false, events);
        await AppendFactsAsync(0, 2);
        var prior = await runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: ct);
        await AppendFactsAsync(2, 3);
        var tail = await events.GetTailCursorAsync(pattern, ct);
        var lost = new IOException("Checkpoint commit failed.");
        checkpoints.Failure = lost;

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(reactor, prior, ct: ct).AsTask());
        var preserved = await checkpoints.LoadAsync(identity, ct);
        var outcomesBeforeRetry = await durability.VerifySettlementsAsync(installation, ct);
        checkpoints.Failure = null;
        var retried = await runner.RunAsync(reactor, preserved, ct: ct);
        var outcomesAfterRetry = await durability.VerifySettlementsAsync(installation, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.Same(lost, failure.InnerException);
        Assert.Equal(prior, preserved);
        Assert.Equal(5, outcomesBeforeRetry);
        Assert.Equal(5, outcomesAfterRetry);
        Assert.Equal(8, timings.Summarize().Count);
        Assert.Equal(tail, retried.Cursor);
        Assert.Equal(retried, await checkpoints.LoadAsync(identity, ct));

        async Task AppendFactsAsync(int start, int count)
        {
            var id = Uuid.CreateVersion4();
            var facts = Enumerable.Range(start, count).Select((index, position) => DomainEventSeed.Attach(
                new ScaleBenchmarkEvent(ScaleInstallation.Fact(index)), id, (ulong)position + 1)).ToArray();
            await events.AppendAsync(new EventStreamAddress(pattern.Realm, pattern.Area!, id.ToString()), 0, facts, ct);
        }
    }

    // Fails before delegating, so the broker keeps whatever checkpoint it already held.
    sealed class FailingCheckpointStore(FitzKvCheckpointStore inner)
        : IProjectionCheckpointStore, IConditionalProjectionCheckpointStore, IReactionCheckpointSourceStore
    {
        internal Exception? Failure { get; set; }

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            inner.LoadAsync(identity, ct);

        public ValueTask SaveAsync(CheckpointIdentity identity, ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
            inner.SaveAsync(identity, checkpoint, ct);

        ValueTask IConditionalProjectionCheckpointStore.SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        ) => Failure is { } failure
            ? ValueTask.FromException(failure)
            : ((IConditionalProjectionCheckpointStore)inner).SaveAsync(identity, expected, checkpoint, ct);

        ValueTask<DomainEventPosition?> IReactionCheckpointSourceStore.ReadCheckpointSourceAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        ) => ((IReactionCheckpointSourceStore)inner).ReadCheckpointSourceAsync(identity, checkpoint, ct);

        ValueTask IReactionCheckpointSourceStore.SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            DomainEventPosition source,
            CancellationToken ct
        ) => Failure is { } failure
            ? ValueTask.FromException(failure)
            : ((IReactionCheckpointSourceStore)inner).SaveAsync(identity, expected, checkpoint, source, ct);
    }

    sealed class TestSlot : IScaleSlot
    {
        public static int Index => 0;
    }
}
