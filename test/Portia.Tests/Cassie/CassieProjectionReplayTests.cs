using static Cntryl.Portia.CassieProjectionIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Verifies versioned repository testing against Cassie without a broker fixture.</summary>
[Trait("Category", "CassieIntegration")]
public sealed class CassieProjectionReplayTests
{
    /// <summary>The public runner can activate and resume a native read model with synthetic events.</summary>
    [Fact]
    public async Task ShouldActivateAndResumeGivenInMemoryRebuildSource()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var events = new InMemoryEventStore();
        var stream = new EventStreamAddress("synthetic", "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var account = Uuid.CreateVersion4();
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        var runner = new ProjectorRunner(events);
        await using var store = new VersionedAccountRepository(database, 1);
        var options = new ProjectionRunOptions { Version = 1 };
        var projector = ProjectorDispatch<VersionedAccountProjector>.Create(
            new VersionedAccountProjector(store), store, "VersionedAccounts", pattern);
        var identity = CheckpointIdentity.ForVersion(projector.Name, pattern, version: 1);

        // Act
        var initial = await runner.RunAsync(projector, ProjectionCheckpoint.Start, options, ct);
        var initialized = await store.ReadAsync(pattern, ct);
        await events.AppendAsync(stream, 1, [DomainEventSeed.Attach(new ValueChanged(625), account, 2)], ct);
        var persisted = await store.LoadCheckpointAsync(identity, ct);
        var resumed = await runner.RunAsync(projector, persisted, options, ct);

        // Assert
        Assert.Equal(500L, initialized.Value);
        Assert.Equal(initial, persisted);
        Assert.NotEqual(initial, resumed);
        Assert.Equal(resumed, await store.LoadCheckpointAsync(identity, ct));
        Assert.Equal(625L, (await store.ReadAsync(pattern, ct)).Value);
    }
}
