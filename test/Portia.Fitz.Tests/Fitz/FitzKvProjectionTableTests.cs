using System.Text.Json.Serialization;

namespace Cntryl.Portia;

/// <summary>Checks typed Fitz rows against the exact batch and committed checkpoint.</summary>
public sealed class FitzKvProjectionTableTests
{
    static readonly CheckpointIdentity Identity = new("accounts", EventStreamPattern.ForPattern("tenant", "ledger"));

    /// <summary>A staged row becomes visible with its checkpoint and survives a later disposal.</summary>
    [Fact]
    public async Task ShouldReadCommittedSnapshotGivenTypedWrite()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var writerStore = new SampleStore(client);
        var checkpoint = new ProjectionCheckpoint(new EventCursor("saved"));
        var table = Table(writerStore);
        var reader = Table(new SampleStore(client));
        var balance = new FitzTableBalance("account", 42);
        await using var batch = await writerStore.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);

        // Act
        var writer = batch.Writes!.Writer(table);
        await writer.PutManyAsync([
            KeyValuePair.Create("account", new FitzTableBalance("account", 1)),
            KeyValuePair.Create("account", balance)
        ], ct);
        var staged = await writer.GetAsync("account", ct);
        await batch.CommitAsync(checkpoint, ct);
        var snapshot = await reader.ReadSnapshotAsync(Identity, "account", ct);

        // Assert
        Assert.Equal(balance, staged);
        Assert.Equal(balance, snapshot.Value.Model);
        Assert.Equal(checkpoint, snapshot.Value.Checkpoint);
        Assert.Equal(Identity, snapshot.Value.Identity);
    }

    /// <summary>The provider persists source evidence in the same committed snapshot as data and progress.</summary>
    [Fact]
    public async Task ShouldCaptureSourceEvidenceGivenCommittedTypedBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = new SampleStore(client);
        var checkpoint = new ProjectionCheckpoint(new EventCursor("committed"));
        var proof = new DomainEventPosition(new EventStreamAddress("tenant", "ledger", "one"), 7, Uuid.CreateVersion4());
        var table = Table(store);
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);

        // Act
        await batch.Writes!.Writer(table).PutAsync("account", new FitzTableBalance("account", 42), ct);
        await ((IProjectionSourceStore)store).StageCheckpointSourceAsync(batch.Writes, proof, ct);
        await batch.CommitAsync(checkpoint, ct);
        var snapshot = await Table(new SampleStore(client)).ReadSnapshotAsync(Identity, "account", ct);

        // Assert
        Assert.Equal(checkpoint, snapshot.Value.Checkpoint);
        Assert.Equal(proof, snapshot.Value.Source);
        Assert.Equal(42, snapshot.Value.Model?.Cents);
    }

    /// <summary>Checkpoint evidence from an earlier commit cannot validate a newer cursor.</summary>
    [Fact]
    public async Task ShouldDiscardStaleSourceGivenCheckpointAdvancedWithoutNewEvidence()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var writer = new SampleStore(client);
        var first = new ProjectionCheckpoint(new EventCursor("first"));
        var next = new ProjectionCheckpoint(new EventCursor("next"));
        var proof = new DomainEventPosition(new EventStreamAddress("tenant", "ledger", "one"), 7, Uuid.CreateVersion4());

        await using (var initial = await writer.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct))
        {
            await ((IProjectionSourceStore)writer).StageCheckpointSourceAsync(initial.Writes!, proof, ct);
            await initial.CommitAsync(first, ct);
        }

        await using (var legacy = await writer.BeginAsync(new ProjectionBatchContext(Identity, first), ct))
            await legacy.CommitAsync(next, ct);

        var table = Table(new SampleStore(client));

        // Act
        var snapshot = await table.ReadSnapshotAsync(Identity, "account", ct);

        // Assert
        Assert.Equal(next, snapshot.Value.Checkpoint);
        Assert.Null(snapshot.Value.Source);
    }

    /// <summary>Corrupt rows and incompatible formats stop serving the read model.</summary>
    [Theory]
    [InlineData("old\0{\"Key\":\"account\",\"Cents\":42}")]
    [InlineData("balances-v1\0{broken")]
    [InlineData("balances-v1\0{\"Key\":\"other\",\"Cents\":42}")]
    public async Task ShouldReturnUnavailableGivenUnsupportedStoredValue(string encoded)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        client.Committed["balance\0account"] = System.Text.Encoding.UTF8.GetBytes(encoded);
        var table = Table(new SampleStore(client));

        // Act
        var result = await table.ReadSnapshotAsync(Identity, "account", ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind);
        Assert.Contains("rebuild", result.Error?.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A bad row or oversized request leaves the batch unchanged.</summary>
    [Fact]
    public async Task ShouldRejectInvalidOrOversizedWritesGivenTypedBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new SampleStore(new FakeKvClient());
        var table = Table(store, limit: 2);
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);
        var writer = batch.Writes!.Writer(table);
        var valid = KeyValuePair.Create("account", new FitzTableBalance("account", 42));
        var other = KeyValuePair.Create("other", new FitzTableBalance("other", 125));
        var invalid = KeyValuePair.Create("invalid", new FitzTableBalance("another", 50));

        // Act
        var validation = await Record.ExceptionAsync(() => writer.PutManyAsync([valid, invalid], ct).AsTask());
        var tooMany = await Record.ExceptionAsync(() => writer.PutManyAsync([valid, other, valid], ct).AsTask());
        var staged = await writer.GetManyAsync(["account", "other"], ct);
        var tooManyReads = await Record.ExceptionAsync(() => writer.GetManyAsync(["account", "other", "extra"], ct).AsTask());

        // Assert
        Assert.IsType<ArgumentException>(validation);
        Assert.IsType<ArgumentOutOfRangeException>(tooMany);
        Assert.IsType<ArgumentOutOfRangeException>(tooManyReads);
        Assert.Empty(staged);
    }

    /// <summary>Typed writers reject tables from another store and writes after disposal.</summary>
    [Fact]
    public async Task ShouldRefuseWriterGivenForeignStoreOrDisposedBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = new SampleStore(client);
        var foreign = Table(new SampleStore(client));
        var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);
        var writer = batch.Writes!.Writer(Table(store));
        var wrong = Record.Exception(() => { _ = batch.Writes!.Writer(foreign); });
        await batch.DisposeAsync();

        // Act
        var closed = await Record.ExceptionAsync(() => writer.PutAsync("account", new FitzTableBalance("account", 12), ct).AsTask());

        // Assert
        Assert.IsType<ArgumentException>(wrong);
        Assert.IsType<ObjectDisposedException>(closed);
        Assert.Empty(client.Committed);
    }

    static FitzKvProjectionTable<string, FitzTableBalance> Table(SampleStore store, int limit = 512) => new(
        store, key => FitzKvProjectionKey.Text("balance", key), "balances-v1", FitzTableJsonContext.Default.FitzTableBalance,
        (key, row) => key == row.Key && row.Cents >= 0, limit);

    sealed class SampleStore(IKvClient client)
        : FitzKvProjectionStore(client, "kv://table-tests/projections/accounts", new ProjectorIdentity(Identity));
}

sealed record FitzTableBalance(string Key, int Cents);

[JsonSerializable(typeof(FitzTableBalance))]
sealed partial class FitzTableJsonContext : JsonSerializerContext;
