namespace Cntryl.Portia;

/// <summary>Attaching to event notifications while a workload runs.</summary>
public sealed class WorkloadNotificationsTests
{
    /// <summary>A refused subscription is tried again after its delay, whatever happens to the wall clock.</summary>
    [Fact]
    public async Task ShouldSubscribeAgainGivenClockSetBackAfterRefusal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var notifier = new RefusingNotifier();
        var registration = new WorkloadRegistration(
            new WorkloadLifecycleDescriptor(static _ => ValueTask.FromResult(default(ProjectionPassResult))),
            "notified", WorkloadScope.Global, options =>
            {
                options.PollInterval = TimeSpan.FromSeconds(1);
                options.MaximumFailureDelay = TimeSpan.FromSeconds(5);
            });
        var notifications = new WorkloadNotifications(notifier, registration, clock, null, ct);
        var pattern = EventStreamPattern.ForPattern("test", "notified");
        await notifications.RefreshAsync(pattern);
        await notifications.RefreshAsync(pattern);
        var refused = notifier.Attempts;

        // Act
        clock.SetBack(TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromSeconds(5));
        await notifications.RefreshAsync(pattern);

        // Assert
        Assert.Equal(1, refused);
        Assert.Equal(2, notifier.Attempts);
    }

    sealed class RefusingNotifier : IDomainEventNotifier
    {
        internal int Attempts { get; private set; }

        public ValueTask<IDomainEventSubscription> SubscribeAsync(EventStreamPattern pattern, CancellationToken ct = default)
        {
            Attempts++;
            return ValueTask.FromException<IDomainEventSubscription>(new IOException("notifications unavailable"));
        }
    }
}
