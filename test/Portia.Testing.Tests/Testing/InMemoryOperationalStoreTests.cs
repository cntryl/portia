namespace Cntryl.Portia.Testing.Tests;

/// <summary>Exercises broker-free persistence for operational workload state.</summary>
public sealed class InMemoryOperationalStoreTests
{
    /// <summary>A blocked workload and its checkpoint remain observable in the in-memory journal.</summary>
    [Fact]
    public async Task ShouldPersistOperationalBlockAndCheckpointInMemoryGivenFailedWorkload()
    {
        // Arrange
        var store = new InMemoryOperationalStore();
        var target = new OperationalTarget("orders", "stream://operations/orders/*", OperationalScope.Global);
        var settings = new OperationalProcessingSettings(8, 32, 1, TimeSpan.TicksPerMillisecond,
            TimeSpan.TicksPerSecond);
        var session = new OperationalSession(store, new OperationalOptions(), new EmptyTopology(), TimeProvider.System);
        var observer = new RecordingObserver();

        // Act
        await session.AcquireAsync(target, "reactor", settings, ProjectionCheckpoint.Start,
            TestContext.Current.CancellationToken);
        await session.RecordFailureAsync(new ProcessorFailureException(target.Identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Reading, error: RequestError.Validation("unavailable")), null,
            TestContext.Current.CancellationToken);
        var blockedState = Assert.Single(await store.ListAsync(OperationalScope.Global,
            TestContext.Current.CancellationToken));
        Assert.True(await store.CompareExchangeAsync(blockedState with
        {
            Revision = blockedState.Revision + 1,
            Block = null
        }, blockedState.Revision, blockedState.OwnerSession, TestContext.Current.CancellationToken));
        await store.DispatchBlockNotificationsAsync(observer, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal([OperationalBlockEvent.Recorded, OperationalBlockEvent.Cleared], observer.Events);
        Assert.Equal(observer.DeliveryIds[0].AttemptId, observer.DeliveryIds[1].AttemptId);
        Assert.Equal(OperationalBlockEvent.Recorded, observer.DeliveryIds[0].Event);
        Assert.Equal(OperationalBlockEvent.Cleared, observer.DeliveryIds[1].Event);
        Assert.Null(await store.ReadAsync(new OperationalTarget("other", "stream://operations/orders/*",
            OperationalScope.Global), TestContext.Current.CancellationToken));
        Assert.Equal(ProjectionCheckpoint.Start,
            await store.LoadAsync(target.Identity, TestContext.Current.CancellationToken));
    }

    sealed class EmptyTopology : IApplicationTopology
    {
        public ApplicationTopology Describe() => new([], [], "test topology");
    }

    sealed class RecordingObserver : IOperationalBlockObserver
    {
        public List<OperationalBlockEvent> Events { get; } = [];
        public List<OperationalBlockDeliveryId> DeliveryIds { get; } = [];

        public ValueTask BlockRecordedAsync(OperationalBlockNotice notice, CancellationToken ct)
        {
            Events.Add(OperationalBlockEvent.Recorded);
            DeliveryIds.Add(notice.DeliveryId(OperationalBlockEvent.Recorded));
            return ValueTask.CompletedTask;
        }

        public ValueTask BlockClearedAsync(
            OperationalBlockNotice notice,
            OperationalBlockClearance clearance,
            CancellationToken ct
        )
        {
            Events.Add(OperationalBlockEvent.Cleared);
            DeliveryIds.Add(notice.DeliveryId(OperationalBlockEvent.Cleared));
            return ValueTask.CompletedTask;
        }
    }
}
