namespace Cntryl.Portia;

/// <summary>Ordinary Fitz checkpoints continue from the progress an operations journal left behind.</summary>
public sealed class OperationalCheckpointResumeTests
{
    const string Route = "kv://test/operations/progress";

    static readonly OperationalTarget Target = new("operational-reactor", "stream://test/operational/*",
        OperationalScope.Global);

    static readonly OperationalProcessingSettings Settings = new(1, 4096, 1, TimeSpan.TicksPerMillisecond,
        TimeSpan.TicksPerSecond);

    /// <summary>The same base route resumes after the last journaled batch, whether or not the journal blocked.</summary>
    /// <param name="blocked">Whether the journal blocked the workload on the second event.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldResumeAfterCommittedBatchGivenCheckpointWrittenByOperations(bool blocked)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var checkpointKey = FitzKvCheckpoints.Key(Target.Identity).ToArray();
        var checkpointRoutes = new List<string>();
        client.BeforePut = (route, key, _) =>
        {
            if (key.Span.SequenceEqual(checkpointKey))
                checkpointRoutes.Add(route);

            return ValueTask.CompletedTask;
        };
        var events = await OperationalExecutionTests.EventsAsync();
        var journal = new FitzOperationalStore(client, Route);
        var session = new OperationalSession(journal, new OperationalOptions(), TimeProvider.System);
        await session.AcquireAsync(Target, ProcessorKinds.Reactor, Settings, ProjectionCheckpoint.Start, ct);
        var before = new OperationalExecutionTests.Effects { Fail = blocked };
        var error = await Record.ExceptionAsync(() => new ReactorRunner(events).RunPassAsync(session,
            OperationalExecutionTests.Reactor(journal, before), ProjectionCheckpoint.Start,
            new ProjectionRunOptions { MaxBatchSize = 1, MaxEventsPerPass = blocked ? 2 : 1 }, ct).AsTask());
        var journaled = checkpointRoutes.ToArray();
        var store = new FitzKvCheckpointStore(client, Route, KvDurability.Sync);
        var after = new OperationalExecutionTests.Effects();

        // Act
        var resumed = await store.LoadAsync(Target.Identity, ct);
        var finished = await new ReactorRunner(events).RunAsync(OperationalExecutionTests.Reactor(store, after), resumed,
            ct: ct);

        // Assert
        Assert.Equal(blocked, error is ProcessorFailureException);
        Assert.Equal(blocked, (await journal.ReadAsync(Target, ct))!.Block is not null);
        Assert.NotEqual(ProjectionCheckpoint.Start, resumed);
        Assert.Single(after.Executions);
        Assert.Empty(before.Ids.Intersect(after.Ids));
        Assert.Equal(await OperationalExecutionTests.TailAsync(events), finished.Cursor.Value);
        Assert.Equal(finished, await store.LoadAsync(Target.Identity, ct));
        Assert.Single(journaled);
        Assert.Equal(2, checkpointRoutes.Count);
        Assert.Single(checkpointRoutes.Distinct());
        Assert.Equal(KvDurability.Sync, client.Transactions.Last(tx => tx.Commits > 0).Durability);
    }
}
