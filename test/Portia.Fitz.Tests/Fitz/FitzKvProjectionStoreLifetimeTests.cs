using System.Globalization;
using System.Text;

namespace Cntryl.Portia;

/// <summary>
///     Covers the window in which a <see cref="FitzKvProjectionStore" />'s shared transaction is
///     valid, from <c>BeginAsync</c> until its batch begins committing or is disposed.
/// </summary>
public sealed class FitzKvProjectionStoreLifetimeTests
{
    static readonly CheckpointIdentity Identity = new("orders", EventStreamPattern.ForPattern("tenant", "orders"));

    /// <summary>
    ///     Verifies a repository write attempted outside a batch fails immediately and says why,
    ///     instead of staging into the previous batch's already-disposed transaction where the write
    ///     is silently lost.
    /// </summary>
    [Fact]
    public async Task ShouldRejectRepositoryWritesGivenDisposedBatch()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new StrayWriteRepository(client, "kv://portia/state/orders");

        var ct = TestContext.Current.CancellationToken;
        var checkpoint = new ProjectionCheckpoint(new EventCursor("1"));
        var first = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);
        var saved = first.Writes!;
        await using (first)
            await first.CommitAsync(checkpoint, ct);

        await using var later = await store.BeginAsync(new ProjectionBatchContext(Identity, checkpoint), ct);

        // Act
        var error = await Record.ExceptionAsync(() => store.AddAsync(saved, "total", 12));

        // Assert
        Assert.Contains("closed", Assert.IsType<ObjectDisposedException>(error).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(checkpoint, await store.LoadCheckpointAsync(Identity, ct));
    }

    /// <summary>
    ///     Verifies a repository write before any batch is opened fails the same way, rather than
    ///     dereferencing the uninitialized transaction.
    /// </summary>
    [Fact]
    public async Task ShouldRejectRepositoryWritesGivenNoOpenBatch()
    {
        // Arrange
        var store = new StrayWriteRepository(new FakeKvClient(), "kv://portia/state/orders");

        // Act
        var exception = await Record.ExceptionAsync(() => store.AddAsync(new ProjectionWriteBatch(Identity), "total", 12));

        // Assert
        _ = Assert.IsType<ArgumentException>(exception);
    }

    /// <summary>
    ///     Verifies a batch that has committed refuses a second commit instead of handing a finished
    ///     transaction another checkpoint write.
    /// </summary>
    [Fact]
    public async Task ShouldRefuseCommitGivenBatchAlreadyCommitted()
    {
        // Arrange
        var store = new StrayWriteRepository(new FakeKvClient(), "kv://portia/state/orders");
        await using var batch =
            await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
        await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("2")), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("already finished", error.Message, StringComparison.Ordinal);
        Assert.Equal("1", (await store.LoadCheckpointAsync(Identity, TestContext.Current.CancellationToken)).Cursor.ToString());
    }

    /// <summary>Verifies a disposed batch refuses to commit.</summary>
    [Fact]
    public async Task ShouldRefuseCommitGivenBatchAlreadyDisposed()
    {
        // Arrange
        var store = new StrayWriteRepository(new FakeKvClient(), "kv://portia/state/orders");
        var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
        await batch.DisposeAsync();

        // Act
        var exception = await Record.ExceptionAsync(() =>
            batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("already finished", error.Message, StringComparison.Ordinal);
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadCheckpointAsync(Identity, TestContext.Current.CancellationToken));
    }

    /// <summary>A repository can stage data but Portia owns the native transaction lifecycle.</summary>
    [Fact]
    public async Task ShouldKeepProgressAtomicGivenAttemptedNativeCommit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = new StrayWriteRepository(client, "kv://portia/state/orders");
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);
        await store.AddAsync(batch.Writes!, "total", 12);

        // Act
        var error = await Record.ExceptionAsync(() => store.NativeTransaction(batch.Writes!).CommitAsync(KvDurability.Sync, ct));

        // Assert
        Assert.Contains("Portia", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.Empty(client.Committed);
        Assert.Equal(0, client.LastTransaction.Commits);
    }

    /// <summary>A captured repository transaction cannot stage writes after Portia commits it.</summary>
    [Fact]
    public async Task ShouldRejectStagingGivenCapturedTransactionAfterCommit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new StrayWriteRepository(new FakeKvClient(), "kv://portia/state/orders");
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);
        var borrowed = store.NativeTransaction(batch.Writes!);
        await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), ct);

        // Act
        var error = await Record.ExceptionAsync(() => borrowed.PutAsync(new byte[] { 1 }, new byte[] { 2 }, ct));

        // Assert
        Assert.Contains("closed", Assert.IsType<ObjectDisposedException>(error).Message, StringComparison.Ordinal);
    }

    sealed class StrayWriteRepository(IKvClient client, string route)
        : FitzKvProjectionStore(client, route, new ProjectorIdentity(Identity))
    {
        public IKvTransaction NativeTransaction(ProjectionWriteBatch batch) => GetBatchTransaction(batch);

        public Task AddAsync(ProjectionWriteBatch batch, string name, int amount) =>
            GetBatchTransaction(batch).PutAsync(Encoding.UTF8.GetBytes("total\0" + name),
                Encoding.UTF8.GetBytes(amount.ToString(CultureInfo.InvariantCulture)));
    }
}
