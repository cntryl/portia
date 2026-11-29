namespace Cntryl.Portia;

/// <summary>Woken passes are admitted ahead of backstop polls when the worker's pass permits are exhausted.</summary>
public sealed class PassGateTests
{
    /// <summary>A released permit goes to a waiting woken pass before an earlier-queued backstop poll.</summary>
    [Fact]
    public async Task ShouldAdmitWokenPassFirstGivenBackstopPollQueuedEarlier()
    {
        // Arrange
        var gate = new PassGate(1);
        await gate.EnterAsync(priority: false, TestContext.Current.CancellationToken);
        var backstop = gate.EnterAsync(priority: false, TestContext.Current.CancellationToken);
        var woken = gate.EnterAsync(priority: true, TestContext.Current.CancellationToken);

        // Act
        gate.Exit();

        // Assert
        await woken.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(backstop.IsCompleted);
        gate.Exit();
        await backstop.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    /// <summary>A cancelled waiter leaves the queue, so the next permit reaches a waiter that still wants it.</summary>
    [Fact]
    public async Task ShouldSkipCancelledWaiterGivenPermitReleased()
    {
        // Arrange
        var gate = new PassGate(1);
        await gate.EnterAsync(priority: false, TestContext.Current.CancellationToken);
        using var abandoned = new CancellationTokenSource();
        var cancelled = gate.EnterAsync(priority: true, abandoned.Token);
        var waiting = gate.EnterAsync(priority: false, TestContext.Current.CancellationToken);
        await abandoned.CancelAsync();

        // Act
        gate.Exit();

        // Assert
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await waiting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    /// <summary>The gate never admits more passes than it has permits.</summary>
    [Fact]
    public async Task ShouldWaitGivenEveryPermitHeld()
    {
        // Arrange
        var gate = new PassGate(2);
        await gate.EnterAsync(priority: true, TestContext.Current.CancellationToken);
        await gate.EnterAsync(priority: false, TestContext.Current.CancellationToken);

        // Act
        var third = gate.EnterAsync(priority: true, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(third.IsCompleted);
        gate.Exit();
        await third.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }
}
