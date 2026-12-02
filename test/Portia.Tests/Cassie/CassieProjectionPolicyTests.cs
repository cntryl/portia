using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Cntryl.Cassie.Diagnostics;

namespace Cntryl.Portia;

/// <summary>Tests the Cassie provider's per-batch write behavior.</summary>
public sealed partial class CassieProjectionIntegrationTests
{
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
                await repository.StageValueAsync(value, timeout.Token);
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

    /// <summary>A discarded first batch leaves neither its rows nor checkpoint metadata behind.</summary>
    [Fact]
    public async Task ShouldRollBackFirstCheckpointGivenDiscardedBatch()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var repository = new AccountRepository(database);
        var identity = Identity("rollback-" + Uuid.CreateVersion4());
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
        await repository.StageValueAsync("discarded", TestContext.Current.CancellationToken);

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
    [InlineData(CassieProjectionWritePolicy.Strict, "strict")]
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
        var actualMode = await repository.ReadWriteModeAsync(TestContext.Current.CancellationToken);
        await repository.StageValueAsync("committed", TestContext.Current.CancellationToken);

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
                    inserts.Add(table);
            }
        };
        ActivitySource.AddActivityListener(listener);

        // Act
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, next), TestContext.Current.CancellationToken);

        // Assert
        Assert.DoesNotContain(database.Checkpoints, inserts);
    }
}
