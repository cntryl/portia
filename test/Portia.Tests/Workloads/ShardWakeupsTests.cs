namespace Cntryl.Portia;

/// <summary>Checks the bounded notification inbox for a shard driver.</summary>
public sealed class ShardWakeupsTests
{
    /// <summary>Overflow preserves a request to check the authoritative sources.</summary>
    [Fact]
    public void ShouldCoalesceKeysAndRequestSweepGivenOverflow()
    {
        // Arrange
        var wakeups = new ShardWakeups(2);
        var hot = new WorkloadIdentity("hot");
        var cold = new WorkloadIdentity("cold");
        var overflow = new WorkloadIdentity("overflow");

        // Act
        wakeups.Signal(hot);
        wakeups.Signal(hot);
        wakeups.Signal(cold);
        wakeups.Signal(overflow);
        var batch = wakeups.Drain();
        var empty = wakeups.Drain();

        // Assert
        Assert.Equal([hot, cold], batch.Keys);
        Assert.True(batch.Sweep);
        Assert.Empty(empty.Keys);
        Assert.False(empty.Sweep);
    }

    /// <summary>A waiter can observe notifications on either side of a drain.</summary>
    [Fact]
    public async Task ShouldSignalBothWaitersGivenAConcurrentDrain()
    {
        // Arrange
        var wakeups = new ShardWakeups(1);
        var identity = new WorkloadIdentity("work");
        var first = wakeups.ObserveChange();

        // Act
        wakeups.Signal(identity);
        _ = wakeups.Drain();
        var second = wakeups.ObserveChange();
        wakeups.Signal(identity);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // Assert
        Assert.NotSame(first, second);
        Assert.Equal(identity, Assert.Single(wakeups.Drain().Keys));
    }
}
