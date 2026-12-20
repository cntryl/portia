namespace Cntryl.Portia;

/// <summary>Checks that native Fitz rows and their checkpoints stay with the store's declared source.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzKvProjectionSourceBindingTests(FitzBrokerFixture broker)
{
    /// <summary>A different area cannot commit rows into the declared source's live resource.</summary>
    [Fact]
    public async Task ShouldKeepDeclaredSnapshotEmptyGivenBatchForDifferentSource()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var realm = "source-binding-" + Uuid.CreateVersion4();
        var declared = new ProjectorIdentity("accounts", EventStreamPattern.ForPattern(realm, "ledger"));
        var other = new CheckpointIdentity(declared.Name, EventStreamPattern.ForPattern(realm, "other"));
        var store = new SourceBoundStore(client.Kv, declared);
        var table = new FitzKvProjectionTable<string, FitzTableBalance>(store,
            key => FitzKvProjectionKey.Text("balance", key), "balances-v1", FitzTableJsonContext.Default.FitzTableBalance);

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var batch = await store.BeginAsync(new ProjectionBatchContext(other, ProjectionCheckpoint.Start), ct);
            await batch.Writes!.Writer(table).PutAsync("one", new FitzTableBalance("one", 42), ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("foreign-checkpoint")), ct);
        });

        // Assert
        var snapshot = await table.ReadSnapshotAsync(declared.Checkpoint, "one", ct);
        Assert.Equal(ProjectionCheckpoint.Start, snapshot.Value.Checkpoint);
        Assert.Null(snapshot.Value.Model);
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains(declared.Checkpoint.Pattern.ToString(), error.Message, StringComparison.Ordinal);
        Assert.Contains(other.Pattern.ToString(), error.Message, StringComparison.Ordinal);
    }

    /// <summary>Identity-based reads require the declared area and resource before opening a transaction.</summary>
    [Theory]
    [InlineData("other", "one")]
    [InlineData("ledger", "other")]
    [InlineData("ledger", null)]
    public async Task ShouldRejectCheckpointReadGivenDifferentBoundSource(string area, string? resource)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var declared = new ProjectorIdentity("accounts", EventStreamPattern.ForTenant("ledger", "one"));
        var other = new CheckpointIdentity(declared.Name, EventStreamPattern.ForPattern("tenant", area, resource));
        var store = new SourceBoundStore(client, declared);

        // Act
        var failure = await Record.ExceptionAsync(() => store.LoadCheckpointAsync(other, ct).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains(other.Pattern.ToString(), error.Message, StringComparison.Ordinal);
        Assert.Empty(client.Transactions);
    }

    /// <summary>A realm-only live read keeps a fixed source's realm.</summary>
    [Fact]
    public async Task ShouldRejectRealmReadGivenDifferentFixedRealm()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var declared = new ProjectorIdentity("accounts", EventStreamPattern.ForPattern("tenant", "ledger"));
        var store = new SourceBoundStore(client, declared);

        // Act
        var failure = await Record.ExceptionAsync(() => store.ReadLiveAsync("other", ct).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains(declared.Checkpoint.Pattern.ToString(), error.Message, StringComparison.Ordinal);
        Assert.Contains("'other'", error.Message, StringComparison.Ordinal);
        Assert.Empty(client.Transactions);
    }

    sealed class SourceBoundStore(IKvClient client, ProjectorIdentity identity)
        : FitzKvProjectionStore(client, "kv://source-binding/projections/accounts", identity)
    {
        internal async ValueTask ReadLiveAsync(string realm, CancellationToken ct)
        {
            await using var transaction = await BeginReadAsync(realm, ct);
        }
    }
}
