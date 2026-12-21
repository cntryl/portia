namespace Cntryl.Portia;

/// <summary>Exercises completion when requesting a worker drain causes a cancellation failure.</summary>
public sealed class PortiaWorkerDrainTests
{
    /// <summary>A cancellation callback failure cannot complete drain before ownership cleanup.</summary>
    [Fact]
    public async Task ShouldJoinOwnershipCleanupGivenCancellationCallbackThrows()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var drain = new PortiaWorkerDrain();
        var signaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFailure = new InvalidOperationException("Cancellation callback failed.");
        using var registration = drain.Token.Register(() =>
        {
            signaled.TrySetResult();
            throw callbackFailure;
        });

        // Act
        var draining = drain.DrainAsync(ct);
        await signaled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var beforeCleanup = await Record.ExceptionAsync(() => draining.WaitAsync(TimeSpan.FromMilliseconds(200), ct));
        var joining = drain.DrainAsync(ct);
        drain.Complete(null);
        var afterCleanup = await Record.ExceptionAsync(() => draining);
        var joinedFailure = await Record.ExceptionAsync(() => joining);

        // Assert
        Assert.IsType<TimeoutException>(beforeCleanup);
        Assert.Same(callbackFailure, Assert.Single(Assert.IsType<AggregateException>(afterCleanup).Flatten().InnerExceptions));
        Assert.Same(afterCleanup, joinedFailure);
    }
}
