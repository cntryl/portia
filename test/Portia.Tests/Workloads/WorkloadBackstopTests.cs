namespace Cntryl.Portia;

/// <summary>A subscribed workload re-reads durable state only when woken or at its slow backstop.</summary>
public sealed class WorkloadBackstopTests
{
    /// <summary>A healthy subscription replaces poll-interval passes; an idle workload makes no further passes.</summary>
    [Fact]
    public async Task ShouldNotPollGivenHealthySubscriptionAndNoWakeup()
    {
        // Arrange
        await using var provider = WorkloadLifecycleTestHost.Create();
        var passes = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var descriptor = new WorkloadLifecycleDescriptor(ct =>
        {
            _ = Interlocked.Increment(ref passes);
            _ = started.TrySetResult();
            return ValueTask.FromResult(new ProjectionPassResult(default, false));
        });
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor, new WorkloadLifecycleNotifier(false));
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Act
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, passes);
    }

    /// <summary>The backstop must be positive.</summary>
    [Fact]
    public void ShouldRejectOptionsGivenNonPositiveBackstop()
    {
        // Arrange
        var options = new WorkloadOptions();

        // Act
        var error = Record.Exception(() => options.BackstopInterval = TimeSpan.Zero);

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(error);
    }
}
