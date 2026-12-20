using System.Text.Json.Serialization;

namespace Cntryl.Portia;

/// <summary>Exercises typed projection rows in the in-memory test store.</summary>
public sealed class InMemoryProjectionTableTests
{
    static readonly EventStreamPattern Pattern = EventStreamPattern.ForPattern("tenant", "accounts");
    static readonly CheckpointIdentity Identity = new("balances", Pattern);

    /// <summary>Test rows and progress obey the same batch conformance as a native projection store.</summary>
    [Fact]
    public async Task ShouldPassProjectionConformanceGivenTypedRows()
    {
        // Arrange
        var probe = new TypedProbe();

        // Act
        var failure = await Record.ExceptionAsync(() => ProjectionStoreConformance.VerifyAsync(
            probe, TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Null(failure);
    }

    /// <summary>Saved application objects do not alter staged or committed rows.</summary>
    [Fact]
    public async Task ShouldIsolateRowsGivenCallerMutatesValue()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectionStore();
        var table = Table(store);
        var value = new MemoryTableValue { Balance = 42 };
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);
        var writer = batch.Writes!.Writer(table);
        var checkpoint = new ProjectionCheckpoint(new EventCursor("stored"));

        // Act
        await writer.PutAsync("opening", value, ct);
        value.Balance = 12;
        var staged = await writer.GetAsync("opening", ct);
        staged!.Balance = 3;
        await batch.CommitAsync(checkpoint, ct);
        await batch.DisposeAsync();
        var snapshot = await table.ReadSnapshotAsync(Identity, "opening", ct);

        // Assert
        Assert.Equal(42, snapshot.Value.Model!.Balance);
        Assert.Equal(checkpoint, snapshot.Value.Checkpoint);
        Assert.Equal(Identity, snapshot.Value.Identity);
    }

    /// <summary>Tables of the same types can stage the same logical key independently.</summary>
    [Fact]
    public async Task ShouldKeepEachTableIsolatedGivenSharedBatchAndKey()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectionStore();
        var first = Table(store);
        var second = Table(store);
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);
        var one = batch.Writes!.Writer(first);
        var two = batch.Writes!.Writer(second);
        var checkpoint = new ProjectionCheckpoint(new EventCursor("two-rows"));

        // Act
        await one.PutAsync("account", new MemoryTableValue { Balance = 1 }, ct);
        await two.PutAsync("account", new MemoryTableValue { Balance = 2 }, ct);
        var oneStaged = await one.GetAsync("account", ct);
        var twoStaged = await two.GetAsync("account", ct);
        await batch.CommitAsync(checkpoint, ct);
        await batch.DisposeAsync();
        var oneSnapshot = await first.ReadSnapshotAsync(Identity, "account", ct);
        var twoSnapshot = await second.ReadSnapshotAsync(Identity, "account", ct);

        // Assert
        Assert.Equal(1, oneStaged!.Balance);
        Assert.Equal(2, twoStaged!.Balance);
        Assert.Equal(1, oneSnapshot.Value.Model!.Balance);
        Assert.Equal(2, twoSnapshot.Value.Model!.Balance);
        Assert.Equal(checkpoint, oneSnapshot.Value.Checkpoint);
        Assert.Equal(checkpoint, twoSnapshot.Value.Checkpoint);
    }

    /// <summary>A query on the writing store must wait until the batch is disposed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectSnapshotGivenBatchOnSameStore(bool committed)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectionStore();
        var table = Table(store);
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);
        await batch.Writes!.Writer(table).PutAsync("opening", new MemoryTableValue { Balance = 42 }, ct);

        if (committed)
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("stored")), ct);

        // Act
        var failure = await Record.ExceptionAsync(() => table.ReadSnapshotAsync(Identity, "opening", ct).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("projection batch is open", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A batch on another store instance leaves this snapshot available.</summary>
    [Fact]
    public async Task ShouldAllowSnapshotGivenBatchOnAnotherStore()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var reader = new InMemoryProjectionStore();
        var table = Table(reader);
        var checkpoint = new ProjectionCheckpoint(new EventCursor("stored"));

        await using (var seed = await reader.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct))
        {
            await seed.Writes!.Writer(table).PutAsync("opening", new MemoryTableValue { Balance = 42 }, ct);
            await seed.CommitAsync(checkpoint, ct);
        }

        var writer = new InMemoryProjectionStore();
        await using var batch = await writer.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);

        // Act
        var snapshot = await table.ReadSnapshotAsync(Identity, "opening", ct);

        // Assert
        Assert.Equal(42, snapshot.Value.Model!.Balance);
        Assert.Equal(checkpoint, snapshot.Value.Checkpoint);
    }

    /// <summary>Disposal only releases the batch that owns it.</summary>
    [Fact]
    public async Task ShouldKeepSnapshotClosedGivenAnotherBatchRemainsOpen()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectionStore();
        var table = Table(store);
        var context = new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start);
        await using var first = await store.BeginAsync(context, ct);
        await using var second = await store.BeginAsync(context, ct);
        await first.DisposeAsync();
        await first.DisposeAsync();

        // Act
        var failure = await Record.ExceptionAsync(() => table.ReadSnapshotAsync(Identity, "opening", ct).AsTask());
        await second.DisposeAsync();
        var snapshot = await table.ReadSnapshotAsync(Identity, "opening", ct);

        // Assert
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Null(snapshot.Value.Model);
        Assert.Equal(ProjectionCheckpoint.Start, snapshot.Value.Checkpoint);
    }

    static InMemoryProjectionTable<string, MemoryTableValue> Table(InMemoryProjectionStore store) =>
        new(store, MemoryTableJsonContext.Default.MemoryTableValue);

    sealed class TypedProbe : IProjectionStoreConformanceProbe
    {
        InMemoryProjectionStore _store = null!;
        InMemoryProjectionTable<string, string> _table = null!;

        public CheckpointIdentity LiveIdentity => Identity;
        public CheckpointIdentity RebuildIdentity => new(Identity.ComponentName, Pattern, "rebuild");

        public ValueTask ResetAsync(CancellationToken ct = default)
        {
            _store = new InMemoryProjectionStore();
            _table = new(_store, MemoryTableJsonContext.Default.String);
            return ValueTask.CompletedTask;
        }

        public ValueTask<IProjectionStoreConformanceSession> OpenSessionAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IProjectionStoreConformanceSession>(new TypedSession(_store, _table));
    }

    sealed class TypedSession(InMemoryProjectionStore store, InMemoryProjectionTable<string, string> table)
        : IProjectionStoreConformanceSession, IProjectionStore
    {
        bool _failCommit;

        public IProjectionStore Store => this;

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            store.LoadCheckpointAsync(identity, ct);

        public async ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
            new Batch(await store.BeginAsync(context, ct), this);

        public ValueTask StageValueAsync(ProjectionWriteBatch batch, string value, CancellationToken ct = default) =>
            batch.Writer(table).PutAsync("conformance", value, ct);

        public async ValueTask<string?> ReadValueAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            (await table.ReadSnapshotAsync(identity, "conformance", ct)).Value.Model;

        public ValueTask FailNextCommitAsync(CancellationToken ct = default)
        {
            _failCommit = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        sealed class Batch(IProjectionBatch inner, TypedSession session) : IProjectionBatch
        {
            public ProjectionWriteBatch? Writes => inner.Writes;

            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                if (!session._failCommit)
                    return inner.CommitAsync(checkpoint, ct);

                session._failCommit = false;
                return ValueTask.FromException(new IOException("Test commit failure."));
            }

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}

sealed class MemoryTableValue
{
    public int Balance { get; set; }
}

[JsonSerializable(typeof(MemoryTableValue))]
[JsonSerializable(typeof(string))]
sealed partial class MemoryTableJsonContext : JsonSerializerContext;
