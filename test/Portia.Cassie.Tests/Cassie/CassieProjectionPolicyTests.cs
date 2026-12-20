using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Diagnostics;

namespace Cntryl.Portia;

/// <summary>Tests the Cassie provider's per-batch write behavior.</summary>
public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>A newly inserted checkpoint does not need to be read back before its batch starts.</summary>
    [Fact]
    public async Task ShouldAvoidSecondReadGivenNewCheckpointWasInserted()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var repository = new AccountRepository(database);
        var identity = Identity("first-read-" + Uuid.CreateVersion4());
        var operations = new ConcurrentBag<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CassieDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.collection.name") is string table && table == database.Checkpoints &&
                    activity.GetTagItem("db.operation.name") is string operation)
                {
                    operations.Add(operation);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        // Act
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, operations.Count(operation => operation == "SELECT"));
        Assert.Equal(1, operations.Count(operation => operation == "INSERT"));
    }

    /// <summary>The replayable declaration does not leak to the next use of the same pooled connection.</summary>
    /// <param name="commit">Whether the first batch commits instead of rolling back.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldRestoreDefaultModeGivenReusedReplayableConnection(bool commit)
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var settings = new CassieConnectionStringBuilder(database.Source.ConnectionString) { MaxPoolSize = 1 };
        await using var source = new CassieDataSource(settings.ConnectionString);
        using var replayable = new CassieProjectionDatabase(source, database.Checkpoints, CassieProjectionWritePolicy.Replayable);
        using var defaultPolicy = new CassieProjectionDatabase(source, database.Checkpoints, CassieProjectionWritePolicy.CassieDefault);
        var identity = Identity("pooled-" + Uuid.CreateVersion4());
        var next = new ProjectionCheckpoint(new EventCursor("1"));
        string? firstMode;
        string? secondMode;
        long firstBackend;
        long secondBackend;

        // Act
        await using (var repository = new AccountRepository(replayable, database.Accounts))
        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start),
                         TestContext.Current.CancellationToken))
        {
            firstMode = await repository.ReadWriteModeAsync(batch.Writes!, TestContext.Current.CancellationToken);
            firstBackend = await repository.ReadBackendIdAsync(batch.Writes!, TestContext.Current.CancellationToken);

            if (commit)
                await batch.CommitAsync(next, TestContext.Current.CancellationToken);
        }

        await using (var repository = new AccountRepository(defaultPolicy, database.Accounts))
        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, commit ? next : ProjectionCheckpoint.Start),
                         TestContext.Current.CancellationToken))
        {
            secondMode = await repository.ReadWriteModeAsync(batch.Writes!, TestContext.Current.CancellationToken);
            secondBackend = await repository.ReadBackendIdAsync(batch.Writes!, TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(firstBackend, secondBackend);
        Assert.Equal("replayable", firstMode);
        Assert.Equal("default", secondMode);
    }

    /// <summary>Retained Fitz events rebuild replayable projection rows and checkpoints after total projection loss.</summary>
    [Fact]
    public async Task ShouldRebuildReplayableProjectionGivenRetainedEventsAfterLoss()
    {
        // Arrange
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed").Register<ValueIncremented>(1, "test.value.incremented")));
        var realm = "replay-loss-" + Uuid.CreateVersion4();
        var identity = Identity(realm);
        var account = Uuid.CreateVersion4();
        DomainEvent[] changes = [new ValueChanged(500), new ValueIncremented(125)];

        for (var index = 0; index < changes.Length; index++)
        {
            changes[index].AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), account, (ulong)index + 1,
                DateTimeOffset.UtcNow));
        }

        await events.AppendAsync(new EventStreamAddress(realm, "accounts", account.ToString()), 0, changes,
            TestContext.Current.CancellationToken);
        var sourceTail = await events.GetTailCursorAsync(identity.Pattern, TestContext.Current.CancellationToken);
        ProjectionCheckpoint originalCheckpoint;
        AccountReadModel? originalRow;

        await using (var original = await Database.OpenAsync())
        {
            using var persistence = new CassieProjectionDatabase(original.Source, original.Checkpoints, CassieProjectionWritePolicy.Replayable);
            await using var repository = new AccountRepository(persistence, original.Accounts);
            originalCheckpoint = await new ProjectorRunner(events).RunAsync(Adapt(repository, identity), ProjectionCheckpoint.Start,
                ct: TestContext.Current.CancellationToken);
            originalRow = await repository.GetAsync(identity, account.ToString(), TestContext.Current.CancellationToken);
        }

        // Act
        await using var recovered = await Database.OpenAsync();
        using var recoveredPersistence = new CassieProjectionDatabase(recovered.Source, recovered.Checkpoints, CassieProjectionWritePolicy.Replayable);
        await using var recoveredRepository = new AccountRepository(recoveredPersistence, recovered.Accounts);
        var beforeCheckpoint = await recoveredRepository.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken);
        var beforeRow = await recoveredRepository.GetAsync(identity, account.ToString(), TestContext.Current.CancellationToken);
        var replayed = await new ProjectorRunner(events).RunAsync(Adapt(recoveredRepository, identity), beforeCheckpoint,
            ct: TestContext.Current.CancellationToken);
        var resumed = await new ProjectorRunner(events).RunAsync(Adapt(recoveredRepository, identity), replayed,
            ct: TestContext.Current.CancellationToken);
        var recoveredCheckpoint = await recoveredRepository.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken);
        var recoveredRow = await recoveredRepository.GetAsync(identity, account.ToString(), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(sourceTail, originalCheckpoint.Cursor);
        Assert.Equal(new AccountReadModel(account.ToString(), 625), originalRow);
        Assert.Equal(ProjectionCheckpoint.Start, beforeCheckpoint);
        Assert.Null(beforeRow);
        Assert.Equal(sourceTail, replayed.Cursor);
        Assert.Equal(replayed, resumed);
        Assert.Equal(replayed, recoveredCheckpoint);
        Assert.Equal(originalRow, recoveredRow);
    }

    /// <summary>Concurrent first batches cannot both publish the same starting checkpoint.</summary>
    [Fact]
    public async Task ShouldFenceConcurrentFirstBatchesGivenSameCheckpoint()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var identity = Identity("race-" + Uuid.CreateVersion4());
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        async Task<(string Value, Exception? Failure)> AttemptAsync(string value)
        {
            await using var repository = new AccountRepository(database);
            await start.Task.WaitAsync(timeout.Token);
            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), timeout.Token);
                await repository.StageValueAsync(batch.Writes!, value, timeout.Token);
                await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor(value)), timeout.Token);
            });
            return (value, failure);
        }

        var first = AttemptAsync("1");
        var second = AttemptAsync("2");

        // Act
        start.SetResult();
        var outcomes = await Task.WhenAll(first, second);

        // Assert
        var winner = Assert.Single(outcomes, outcome => outcome.Failure is null);
        var loser = Assert.Single(outcomes, outcome => outcome.Failure is not null);
        Assert.IsType<ProjectionConcurrencyException>(loser.Failure);
        await using var reader = new AccountRepository(database);
        Assert.Equal(winner.Value, await reader.ReadValueAsync(identity, TestContext.Current.CancellationToken));
        Assert.Equal(new ProjectionCheckpoint(new EventCursor(winner.Value)), await reader.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken));
    }

    /// <summary>Writers that both start from an existing checkpoint cannot both advance it.</summary>
    [Fact]
    public async Task ShouldRejectStaleWriterGivenExistingCheckpoint()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var identity = Identity("stale-" + Uuid.CreateVersion4());
        var existing = new ProjectionCheckpoint(new EventCursor("1"));
        await using (var seed = new AccountRepository(database))
        {
            await using var batch = await seed.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start),
                TestContext.Current.CancellationToken);
            await seed.StageValueAsync(batch.Writes!, "1", TestContext.Current.CancellationToken);
            await batch.CommitAsync(existing, TestContext.Current.CancellationToken);
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        async Task<(string Value, Exception? Failure)> AttemptAsync(string value)
        {
            await using var repository = new AccountRepository(database);
            await start.Task.WaitAsync(timeout.Token);
            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, existing), timeout.Token);
                await repository.StageValueAsync(batch.Writes!, value, timeout.Token);
                await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor(value)), timeout.Token);
            });
            return (value, failure);
        }

        var first = AttemptAsync("2");
        var second = AttemptAsync("3");

        // Act
        start.SetResult();
        var outcomes = await Task.WhenAll(first, second);

        // Assert
        var winner = Assert.Single(outcomes, outcome => outcome.Failure is null);
        var loser = Assert.Single(outcomes, outcome => outcome.Failure is not null);
        Assert.IsType<ProjectionConcurrencyException>(loser.Failure);
        await using var reader = new AccountRepository(database);
        Assert.Equal(winner.Value, await reader.ReadValueAsync(identity, TestContext.Current.CancellationToken));
        Assert.Equal(new ProjectionCheckpoint(new EventCursor(winner.Value)), await reader.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken));
    }

    /// <summary>A discarded first batch leaves neither its rows nor checkpoint metadata behind.</summary>
    [Fact]
    public async Task ShouldRollBackFirstCheckpointGivenDiscardedBatch()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var repository = new AccountRepository(database);
        var identity = Identity("rollback-" + Uuid.CreateVersion4());
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
        await repository.StageValueAsync(batch.Writes!, "discarded", TestContext.Current.CancellationToken);

        // Act
        await batch.DisposeAsync();

        // Assert
        Assert.Null(await repository.ReadValueAsync(identity, TestContext.Current.CancellationToken));
        await using var connection = await database.Source.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {database.Checkpoints}";
        Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken), CultureInfo.InvariantCulture));
    }

    /// <summary>Explicit policies execute on Cassie and atomically commit rows with their checkpoint.</summary>
    /// <param name="policy">The configured transaction policy.</param>
    /// <param name="expectedMode">The mode reported inside the transaction.</param>
    [Theory]
    [InlineData(CassieProjectionWritePolicy.CassieDefault, "default")]
    [InlineData(CassieProjectionWritePolicy.Replayable, "replayable")]
    public async Task ShouldCommitRowsAndCheckpointGivenWritePolicy(CassieProjectionWritePolicy policy, string expectedMode)
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        using var persistence = new CassieProjectionDatabase(database.Source, database.Checkpoints, policy);
        await using var repository = new AccountRepository(persistence, database.Accounts);
        var identity = Identity("policy-" + Uuid.CreateVersion4());
        var checkpoint = new ProjectionCheckpoint(new EventCursor("1"));
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
        var actualMode = await repository.ReadWriteModeAsync(batch.Writes!, TestContext.Current.CancellationToken);
        await repository.StageValueAsync(batch.Writes!, "committed", TestContext.Current.CancellationToken);

        // Act
        await batch.CommitAsync(checkpoint, TestContext.Current.CancellationToken);

        // Assert
        await batch.DisposeAsync();
        Assert.Equal(expectedMode, actualMode);
        Assert.Equal("committed", await repository.ReadValueAsync(identity, TestContext.Current.CancellationToken));
        Assert.Equal(checkpoint, await repository.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken));
    }

    /// <summary>Existing checkpoint metadata does not need another insert.</summary>
    [Fact]
    public async Task ShouldSkipCheckpointInsertGivenExistingCheckpoint()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var repository = new AccountRepository(database);
        var identity = Identity("existing-" + Uuid.CreateVersion4());
        var next = new ProjectionCheckpoint(new EventCursor("1"));
        await using (var first = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
            await first.CommitAsync(next, TestContext.Current.CancellationToken);
        var inserts = new ConcurrentBag<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CassieDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.operation.name") is "INSERT"
                    && activity.GetTagItem("db.collection.name") is string table)
                {
                    inserts.Add(table);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        // Act
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, next), TestContext.Current.CancellationToken);

        // Assert
        Assert.DoesNotContain(database.Checkpoints, inserts);
    }
}
