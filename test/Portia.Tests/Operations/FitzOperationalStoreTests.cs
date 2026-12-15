namespace Cntryl.Portia;

/// <summary>Qualifies synchronous journaling and atomic completion against the Fitz transaction contract.</summary>
public sealed class FitzOperationalStoreTests
{
    static readonly OperationalTarget Target = new("reactor", "stream://tenant/orders/*",
        OperationalScope.ForTenant(new TenantId("tenant")));

    /// <summary>Only the committed write produces a delivery, including when its acknowledgement is lost.</summary>
    [Fact]
    public async Task ShouldPublishOneNoticeGivenFailedFencedAndUncertainBlockWrites()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var options = new OperationalOptions { BlockNotificationScopes = [Target.Scope] };
        var store = new FitzOperationalStore(client, "kv://test/state/progress", options.BlockNotificationScopes);
        var state = new OperationalProcessorState(Target, "reactor", Guid.NewGuid(), 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [], null, [], [], [], 0, DateTimeOffset.UnixEpoch);
        Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        var blocked = state with { Revision = 2, Block = new OperationalBlock(Guid.NewGuid(), 2) };
        var fenced = await store.CompareExchangeAsync(blocked, 1, Guid.NewGuid(), ct);
        client.CommitFailure = new IOException("commit rejected");
        var rejected = await Record.ExceptionAsync(() => store.CompareExchangeAsync(blocked, 1, state.OwnerSession, ct).AsTask());
        client.CommitFailure = null;
        var unpublished = await store.ClaimAsync(Target, DateTimeOffset.UtcNow, ct);
        client.CommitAcknowledgementFailure = new IOException("response lost");
        var lost = await Record.ExceptionAsync(() => store.CompareExchangeAsync(blocked, 1, state.OwnerSession, ct).AsTask());
        client.CommitAcknowledgementFailure = null;

        // Act
        var replay = await store.CompareExchangeAsync(blocked, 1, state.OwnerSession, ct);

        // Assert
        Assert.False(fenced);
        Assert.IsType<IOException>(rejected);
        Assert.Null(unpublished);
        Assert.IsType<IOException>(lost);
        Assert.False(replay);
        var claim = await store.ClaimAsync(Target, DateTimeOffset.UtcNow, ct);
        Assert.Equal(blocked.Block.AttemptId, claim!.Delivery.Notice.AttemptId);
        Assert.True(await store.SettleAsync(Target, claim, null, ct));
        Assert.Null(await store.ClaimAsync(Target, DateTimeOffset.UtcNow, ct));
    }

    /// <summary>Reactor progress, confirmation, and clearance share the same commit.</summary>
    [Fact]
    public async Task ShouldCommitClearanceWithCheckpointGivenMatchingReactorReceipt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var options = new OperationalOptions { BlockNotificationScopes = [Target.Scope] };
        var store = new FitzOperationalStore(client, "kv://test/state/progress", options.BlockNotificationScopes);
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var topology = new ApplicationTopology([], [], "unknown");
        var failed = new OperationalAttempt(Guid.NewGuid(), owner, now, now, "failed", null, "next",
            [], [], "unknown", topology);
        var running = failed with { Id = Guid.NewGuid(), Outcome = "running", CompletedAt = null };
        var state = new OperationalProcessorState(Target, "reactor", owner, 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [failed, running],
            new OperationalBlock(failed.Id, 1), [], [], [], 1, now);
        Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        var record = await store.ClaimAsync(Target, now, ct);
        Assert.True(await store.SettleAsync(Target, record!, null, ct));
        var clearance = new OperationalBlockClearance(OperationalBlockClearanceReason.ConfirmedRepair, Guid.NewGuid());
        var next = state with
        {
            Revision = 2,
            Checkpoint = "next",
            Block = null,
            BlockClearance = clearance,
            Attempts = [running with { Outcome = "committed", CompletedAt = now }]
        };
        client.CommitFailure = new IOException("commit rejected");
        var rejected = await Record.ExceptionAsync(() =>
            store.CommitAsync(next, 1, owner, running.Id, null, "next", ct).AsTask());
        client.CommitFailure = null;
        var unpublished = await store.ClaimAsync(Target, now, ct);

        // Act
        var committed = await store.CommitAsync(next, 1, owner, running.Id, null, "next", ct);

        // Assert
        Assert.IsType<IOException>(rejected);
        Assert.Null(unpublished);
        Assert.True(committed);
        Assert.Equal("next", (await store.LoadAsync(Target.Identity, ct)).Cursor.Value);
        Assert.Null((await store.ReadAsync(Target, ct))!.Block);
        var delivery = await store.ClaimAsync(Target, now, ct);
        Assert.Equal(clearance, delivery!.Delivery.Clearance);
        Assert.Equal(record!.Delivery.Notice, delivery.Delivery.Notice);
    }

    /// <summary>Unfenced writes cannot replace authoritative operational progress.</summary>
    [Fact]
    public async Task ShouldPreserveProgressGivenUnfencedWriteAttempt()
    {
        // Arrange
        var client = new FakeKvClient();
        var checkpoints = new FitzKvCheckpointStore(client, "kv://test/state/progress", KvDurability.Sync);
        var checkpoint = new ProjectionCheckpoint(new EventCursor("opaque/not-a-number:99"));
        await checkpoints.SaveAsync(Target.Identity, checkpoint, TestContext.Current.CancellationToken);
        var operations = new FitzOperationalStore(client, "kv://test/state/progress");

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await operations.SaveAsync(Target.Identity, ProjectionCheckpoint.Start, TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal(checkpoint, await operations.LoadAsync(Target.Identity, TestContext.Current.CancellationToken));
    }

    /// <summary>A failed commit preserves both progress and running evidence, and rejects stale owners.</summary>
    [Fact]
    public async Task ShouldCommitReceiptAndCheckpointTogetherGivenOperationalState()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var owner = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var attempt = new OperationalAttempt(attemptId, owner, DateTimeOffset.UtcNow, null, "running", null,
            "opaque:next", [new OperationalSource("stream://tenant/orders/order", "event", 0, "opaque:next")], [],
            "unknown", new ApplicationTopology([], [], "unknown"));

        // Act
        var state = new OperationalProcessorState(Target, "reactor", owner, 1, null,
            new OperationalProcessingSettings(1, 1, 3, 1, 1), [attempt], null, [], [], [], 0, DateTimeOffset.UtcNow);

        // Assert
        Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, TestContext.Current.CancellationToken));
        var next = state with
        {
            Revision = 2,
            Checkpoint = "opaque:next",
            Attempts =
            [
                attempt with
                {
                    Outcome = "committed", CompletedAt = DateTimeOffset.UtcNow
                }
            ]
        };
        Assert.False(await store.CommitAsync(next, 1, Guid.NewGuid(), attemptId, null, "opaque:next", TestContext.Current.CancellationToken));
        client.CommitFailure = new IOException("injected commit failure");
        _ = await Assert.ThrowsAsync<IOException>(() =>
            store.CommitAsync(next, 1, owner, attemptId, null, "opaque:next", TestContext.Current.CancellationToken).AsTask());
        client.CommitFailure = null;
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadAsync(Target.Identity, TestContext.Current.CancellationToken));
        Assert.Equal("running", Assert.Single((await store.ReadAsync(Target, TestContext.Current.CancellationToken))!.Attempts).Outcome);
        Assert.True(await store.CommitAsync(next, 1, owner, attemptId, null, "opaque:next", TestContext.Current.CancellationToken));
        Assert.Equal("opaque:next", (await store.LoadAsync(Target.Identity, TestContext.Current.CancellationToken)).Cursor.Value);
        Assert.Equal("committed", Assert.Single((await store.ReadAsync(Target, TestContext.Current.CancellationToken))!.Attempts).Outcome);
        Assert.All(client.Transactions.Where(t => t.Commits > 0), t => Assert.Equal(KvDurability.Sync, t.Durability));
        Assert.Empty(client.WriteLocks);
    }

    /// <summary>Tenant operational documents use independent Fitz resources.</summary>
    [Fact]
    public async Task ShouldDeriveIndependentResourcesGivenTenantJournals()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        _ = await store.ReadAsync(Target, TestContext.Current.CancellationToken);
        var firstRoute = client.LastTransaction.Route;
        var other = Target with
        {
            Pattern = "stream://other/orders/*",
            Scope = OperationalScope.ForTenant(new TenantId("other"))
        };

        // Act
        _ = await store.ReadAsync(other, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotEqual(firstRoute, client.LastTransaction.Route);
        Assert.Equal(FitzKvCheckpoints.WorkloadRoute("kv://test/state/progress", Target.Identity), firstRoute);
    }

    /// <summary>Listing operational state reads its matching resources in one Fitz KV batch.</summary>
    [Fact]
    public async Task ShouldBatchOperationalResourcesGivenScopeListing()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var other = Target with { Processor = "projector", Pattern = "stream://tenant/accounts/*" };
        var settings = new OperationalProcessingSettings(1, 1, 3, 1, 1);

        foreach (var target in new[] { Target, other })
        {
            var state = new OperationalProcessorState(target, "processor", Guid.Empty, 1, null,
                settings, [], null, [], [], [], 0, DateTimeOffset.UtcNow);
            Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty,
                TestContext.Current.CancellationToken));
        }

        client.BatchRequestCounts.Clear();

        // Act
        var states = await store.ListAsync(Target.Scope, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, states.Count);
        Assert.Equal([1, 2], client.BatchRequestCounts);
    }
}
