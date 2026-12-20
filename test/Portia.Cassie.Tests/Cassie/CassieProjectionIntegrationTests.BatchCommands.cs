using System.Data;
using System.Data.Common;

namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>A batch command supports parameterized execution while Portia retains transaction ownership.</summary>
    [Fact]
    public async Task ShouldRetainNativeOwnershipGivenBorrowedProjectionCommand()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var repository = new BatchCommandRepository(database);
        var identity = Identity("command-ownership");
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        await using var command = repository.OpenCommand(batch.Writes!, "SELECT CAST(@answer AS BIGINT)");
        var parameter = command.CreateParameter();
        parameter.ParameterName = "answer";
        parameter.Value = 42L;
        _ = command.Parameters.Add(parameter);

        // Act
        var scalar = await command.ExecuteScalarAsync(ct);
        var connection = command.Connection;
        var transaction = command.Transaction;
        var rebind = Record.Exception(() => command.Connection = null);
        var detach = Record.Exception(() => command.Transaction = null);

        // Assert
        Assert.Equal(42L, scalar);
        Assert.Null(connection);
        Assert.Null(transaction);
        Assert.IsType<InvalidOperationException>(rebind);
        Assert.IsType<InvalidOperationException>(detach);
        Assert.Equal(ProjectionCommitOutcome.NotCommitted, Assert.IsAssignableFrom<IProjectionCommitEvidence>(batch).CommitOutcome);
    }

    /// <summary>A reader cannot close the connection owned by the projection batch.</summary>
    [Fact]
    public async Task ShouldRejectConnectionClosureGivenBorrowedProjectionReader()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var repository = new BatchCommandRepository(database);
        var identity = Identity("reader-ownership");
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        await using var command = repository.OpenCommand(batch.Writes!, "SELECT 1");

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.CloseConnection, ct);
        });

        // Assert
        Assert.IsType<InvalidOperationException>(failure);
    }

    /// <summary>Signaling an open batch still permits a borrowed command's native cancel operation.</summary>
    [Fact]
    public async Task ShouldCancelBorrowedCommandGivenCanceledOpenBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var batchCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var database = await Database.OpenAsync();
        await using var repository = new BatchCommandRepository(database);
        var identity = Identity("cancel-open-command");
        await using var batch = await repository.BeginAsync(
            new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), batchCancellation.Token);
        await using var command = repository.OpenCommand(batch.Writes!, "SELECT 1");

        // Act
        await batchCancellation.CancelAsync();
        var failure = Record.Exception(command.Cancel);

        // Assert
        Assert.Null(failure);
    }

    /// <summary>Async command APIs report canceled batch access on their returned task.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReturnCanceledTaskGivenCanceledBatch(bool prepare)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var batchCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var database = await Database.OpenAsync();
        await using var repository = new BatchCommandRepository(database);
        var identity = Identity("canceled-command-task");
        await using var batch = await repository.BeginAsync(
            new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), batchCancellation.Token);
        await using var command = repository.OpenCommand(batch.Writes!, "SELECT 1");
        await batchCancellation.CancelAsync();
        Task? pending = null;

        // Act
        var invocation = Record.Exception(() =>
        {
            pending = prepare ? command.PrepareAsync(ct) : command.ExecuteScalarAsync(ct);
        });
        var cancellation = pending is not null ? await Record.ExceptionAsync(() => pending) : null;

        // Assert
        Assert.Null(invocation);
        Assert.IsAssignableFrom<OperationCanceledException>(cancellation);
        Assert.True(pending?.IsCanceled);
    }

    /// <summary>Only the batch can publish a checkpoint, after which its commands cannot run again.</summary>
    [Fact]
    public async Task ShouldRejectBorrowedCommandGivenCommittedProjectionBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var repository = new BatchCommandRepository(database);
        var identity = Identity("command-after-commit");
        var checkpoint = new ProjectionCheckpoint(new EventCursor("command-checkpoint"));
        var source = new DomainEventPosition(new EventStreamAddress(identity.Pattern.Realm, "accounts", "one"), 0, Uuid.CreateVersion4());
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        await using var command = repository.OpenCommand(batch.Writes!, "SELECT 1");
        await ((IProjectionSourceStore)repository).StageCheckpointSourceAsync(batch.Writes!, source, ct);

        // Act
        await batch.CommitAsync(checkpoint, ct);
        var stale = await Record.ExceptionAsync(() => command.ExecuteScalarAsync(ct));
        var staleCancellation = Record.Exception(command.Cancel);
        await batch.DisposeAsync();

        // Assert
        Assert.IsType<ObjectDisposedException>(stale);
        Assert.IsType<ObjectDisposedException>(staleCancellation);
        Assert.Equal(ProjectionCommitOutcome.Committed, Assert.IsAssignableFrom<IProjectionCommitEvidence>(batch).CommitOutcome);
        Assert.Equal(checkpoint, await repository.LoadCheckpointAsync(identity, ct));
        Assert.Equal(source, await ((IProjectionSourceStore)repository).ReadCheckpointSourceAsync(new ProjectionBatchContext(identity, checkpoint), ct));
    }

    sealed class BatchCommandRepository(Database database) : CassieProjectionStore(database.Persistence, "AccountProjector")
    {
        public DbCommand OpenCommand(ProjectionWriteBatch batch, string sql) => CreateCommand(batch, sql);
    }
}
