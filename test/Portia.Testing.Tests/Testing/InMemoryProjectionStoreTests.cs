namespace Cntryl.Portia;

/// <summary>Checks the in-memory projection store keeps the projection checkpoint contract.</summary>
public sealed class InMemoryProjectionStoreTests
{
    static readonly EventStreamPattern Pattern = EventStreamPattern.ForPattern("test", "projectors");

    /// <summary>Staged application writes roll back with the batch instead of remaining visible to reads.</summary>
    [Fact]
    public async Task ShouldRollbackStagedWriteGivenDisposedBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new JournaledStore("previously committed");
        var undos = new List<string>();
        var batch = await store.BeginAsync(
            new ProjectionBatchContext(new CheckpointIdentity("projector", Pattern), ProjectionCheckpoint.Start), ct);
        store.StageTestWrite("committed-only", () => undos.Add("committed-only"));
        var beforeDisposal = store.ReadTestWrite();

        // Act
        await batch.DisposeAsync();

        // Assert
        Assert.Equal("previously committed", beforeDisposal);
        Assert.Equal("previously committed", store.ReadTestWrite());
        Assert.Empty(undos);
    }

    /// <summary>A failed apply undoes attempted writes once and leaves the checkpoint available for replay.</summary>
    [Fact]
    public async Task ShouldUndoOnlyAttemptedWritesGivenCommitFails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new JournaledStore("previously committed");
        var identity = new CheckpointIdentity("projector", Pattern);
        var undos = new List<string>();
        var batch = await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        store.StageTestWrite("first", () => undos.Add("first"));
        store.StageTestWrite("failure", () => undos.Add("failure"), fail: true);
        store.StageTestWrite("unattempted", () => undos.Add("unattempted"));

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            await using (batch)
                await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("failed")), ct);
        });

        // Assert
        Assert.Equal("Apply failed.", Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(["failure", "first"], undos);
        Assert.Equal("previously committed", store.ReadTestWrite());
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>Repeated repository access within a batch reuses its staged state.</summary>
    [Fact]
    public async Task ShouldReuseBatchStateGivenRepeatedReads()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new JournaledStore("initial");
        var identity = new CheckpointIdentity("orders", EventStreamPattern.ForPattern("test"));
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        var initial = store.State();
        var same = true;

        // Act
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var index = 0; index < 4096; index++)
            same &= ReferenceEquals(initial, store.State());

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.True(same);
        Assert.True(allocated < 8192, $"Batch state lookups allocated {allocated:N0} bytes.");
    }

    sealed class JournaledStore(string initial) : InMemoryProjectionStore
    {
        internal object State() => GetBatchState(static () => new object());

        string _value = initial;

        public void StageTestWrite(string value, Action? traceUndo = null, bool fail = false)
        {
            var previous = _value;
            StageWrite(() =>
            {
                _value = value;

                if (fail)
                    throw new InvalidOperationException("Apply failed.");
            }, () =>
            {
                _value = previous;
                traceUndo?.Invoke();
            });
        }

        public string ReadTestWrite() => _value;
    }

    /// <summary>An abandoned batch cannot advance a checkpoint even when no other writer has advanced it.</summary>
    [Fact]
    public async Task ShouldRejectCommitGivenDisposedBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectionStore();
        var identity = new CheckpointIdentity("projector", Pattern);
        var batch = await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        await batch.DisposeAsync();

        // Act
        var error = await Record.ExceptionAsync(() =>
            batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("abandoned")), ct).AsTask());

        // Assert
        _ = Assert.IsType<ObjectDisposedException>(error);
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>A batch begun from a checkpoint another batch has since advanced cannot commit.</summary>
    [Fact]
    public async Task ShouldRejectCommitGivenStaleBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectionStore();
        var identity = new CheckpointIdentity("projector", Pattern);
        var advanced = new ProjectionCheckpoint(new EventCursor("first"));
        await using var first = await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        await using var stale = await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        await first.CommitAsync(advanced, ct);

        // Act
        var error = await Record.ExceptionAsync(() =>
            stale.CommitAsync(new ProjectionCheckpoint(new EventCursor("stale")), ct).AsTask());

        // Assert
        _ = Assert.IsType<ProjectionConcurrencyException>(error);
        Assert.Equal(advanced, await store.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>Tenant workloads sharing one store commit concurrently without losing progress.</summary>
    [Fact]
    public async Task ShouldKeepEveryCheckpointGivenConcurrentCommits()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryProjectionStore();
        var identities = Enumerable.Range(0, 2_000)
            .Select(index => new CheckpointIdentity("projector", EventStreamPattern.ForPattern("tenant-" + index, "projectors")))
            .ToArray();

        // Act
        await Parallel.ForEachAsync(identities, ct, async (identity, token) =>
        {
            await using var batch = await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), token);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor(identity.Pattern.Realm)), token);
        });

        // Assert
        foreach (var identity in identities)
        {
            Assert.Equal(new ProjectionCheckpoint(new EventCursor(identity.Pattern.Realm)),
                await store.LoadCheckpointAsync(identity, ct));
        }
    }
}
