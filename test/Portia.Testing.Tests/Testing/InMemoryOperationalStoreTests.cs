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
        var attemptId = Assert.Single(blockedState.Attempts).Id;
        var running = blockedState with
        {
            Revision = blockedState.Revision + 1,
            Attempts = [.. blockedState.Attempts.Select(attempt => attempt with
            {
                Outcome = OperationalAttemptOutcomes.Running,
                NextCheckpoint = "next"
            })]
        };
        Assert.True(await store.CompareExchangeAsync(running, blockedState.Revision, blockedState.OwnerSession,
            TestContext.Current.CancellationToken));
        var completed = running with
        {
            Revision = running.Revision + 1,
            Checkpoint = "next",
            Attempts = [.. running.Attempts.Select(attempt => attempt with
            {
                Outcome = OperationalAttemptOutcomes.Committed,
                NextCheckpoint = "next"
            })],
            Block = null,
            BlockClearance = new OperationalBlockClearance(OperationalBlockClearanceReason.ConfirmedRepair)
        };
        Assert.True(await store.CommitAsync(completed, running.Revision, running.OwnerSession, attemptId,
            expectedCheckpoint: null, nextCheckpoint: "next", TestContext.Current.CancellationToken));
        await store.DispatchBlockNotificationsAsync(observer, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal([OperationalBlockEvent.Recorded, OperationalBlockEvent.Cleared], observer.Events);
        Assert.Equal(observer.DeliveryIds[0].AttemptId, observer.DeliveryIds[1].AttemptId);
        Assert.Equal(OperationalBlockEvent.Recorded, observer.DeliveryIds[0].Event);
        Assert.Equal(OperationalBlockEvent.Cleared, observer.DeliveryIds[1].Event);
        Assert.Equal(observer.DeliveryIds[0].FailureRevision, observer.DeliveryIds[1].FailureRevision);
        Assert.Equal(OperationalBlockClearanceReason.ConfirmedRepair, Assert.Single(observer.Clearances));
        Assert.Null(await store.ReadAsync(new OperationalTarget("other", "stream://operations/orders/*",
            OperationalScope.Global), TestContext.Current.CancellationToken));
        Assert.Equal(new ProjectionCheckpoint(new EventCursor("next")),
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
        public List<OperationalBlockClearanceReason> Clearances { get; } = [];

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
            Clearances.Add(clearance.Reason);
            return ValueTask.CompletedTask;
        }
    }
}
