using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using ConnectionState = System.Data.ConnectionState;

namespace Cntryl.Portia;

/// <summary>Verifies the commit evidence a relational projection batch reports to the runner.</summary>
public sealed class RelationalProjectionStoreTests
{
    static readonly CheckpointIdentity Identity = new("orders", EventStreamPattern.ForPattern("tenant", "orders"));

    /// <summary>
    ///     A failure staging the checkpoint, or a missing locked checkpoint, did not commit. A failed
    ///     commit call is unconfirmed, and an acknowledged commit committed.
    /// </summary>
    /// <param name="failure">Where the commit fails, or <c>none</c>.</param>
    /// <param name="expected">The evidence the batch must report.</param>
    [Theory]
    [InlineData("write", ProjectionCommitOutcome.NotCommitted)]
    [InlineData("missing", ProjectionCommitOutcome.NotCommitted)]
    [InlineData("commit", ProjectionCommitOutcome.Unconfirmed)]
    [InlineData("none", ProjectionCommitOutcome.Committed)]
    public async Task ShouldReportCommitOutcomeGivenCommitStage(string failure, ProjectionCommitOutcome expected)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var source = new FakeDataSource(failure == "commit");
        var store = new FakeStore(source, failure);
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);

        // Act
        var error = await Record.ExceptionAsync(() =>
            batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), ct).AsTask());

        // Assert
        Assert.Equal(failure == "none", error is null);
        Assert.Equal(expected, Assert.IsAssignableFrom<IProjectionCommitEvidence>(batch).CommitOutcome);
        Assert.Equal(failure is "commit" or "none" ? 1 : 0, source.Commits);
    }

    sealed class FakeStore(DbDataSource source, string failure)
        : RelationalProjectionStore(source, "orders", IsolationLevel.ReadCommitted)
    {
        protected override ValueTask<ProjectionCheckpoint> ReadCheckpointAsync(
            DbConnection connection,
            CheckpointIdentity identity,
            CancellationToken ct
        ) => ValueTask.FromResult(ProjectionCheckpoint.Start);

        protected override ValueTask<ProjectionCheckpoint> LockCheckpointAsync(
            DbTransaction transaction,
            CheckpointIdentity identity,
            CancellationToken ct
        ) => ValueTask.FromResult(ProjectionCheckpoint.Start);

        protected override ValueTask<bool> WriteCheckpointAsync(
            DbTransaction transaction,
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        ) => failure == "write"
            ? ValueTask.FromException<bool>(new IOException("checkpoint write failed"))
            : ValueTask.FromResult(failure != "missing");
    }

    sealed class FakeDataSource(bool failCommit) : DbDataSource
    {
        public int Commits { get; set; }

        public override string ConnectionString => "fake";

        protected override DbConnection CreateDbConnection() => new FakeConnection(this, failCommit);
    }

    sealed class FakeConnection(FakeDataSource source, bool failCommit) : DbConnection
    {
        ConnectionState _state = ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString { get; set; } = "fake";

        public override string Database => "fake";

        public override string DataSource => "fake";

        public override string ServerVersion => "1";

        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() => _state = ConnectionState.Closed;

        public override void Open() => _state = ConnectionState.Open;

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            new FakeTransaction(this, isolationLevel, () =>
            {
                source.Commits++;

                if (failCommit)
                    throw new IOException("connection lost during commit");
            });

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    sealed class FakeTransaction(DbConnection connection, IsolationLevel isolationLevel, Action commit) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => isolationLevel;

        protected override DbConnection DbConnection => connection;

        public override void Commit() => commit();

        public override void Rollback()
        {
        }
    }
}
