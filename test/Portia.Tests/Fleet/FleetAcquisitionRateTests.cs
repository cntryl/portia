namespace Cntryl.Portia;

/// <summary>New partition competitions are spread over reconciliations instead of starting in one burst.</summary>
public sealed class FleetAcquisitionRateTests
{
    /// <summary>One reconciliation starts at most the configured number of new competitions.</summary>
    [Fact]
    public async Task ShouldStartAtMostTheLimitGivenMorePartitionsAssignedThanTheLimit()
    {
        // Arrange
        var clock = new ManualTestClock();
        var leases = new CountingLeaseCompetitor();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership(), timeProvider: clock);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ReconciliationInterval = TimeSpan.FromMinutes(5),
            MaxAcquisitionsPerReconciliation = 50
        };
        var partitions = Enumerable.Range(0, 120).Select(index => $"lease://portia/rate/p{index}").ToArray();
        using var lifetime = new CancellationTokenSource();
        var run = runner.RunAsync(partitions, (_, _) => Task.CompletedTask, options, lifetime.Token);
        _ = await clock.WaitForDelayAsync(lifetime.Token);
        await leases.WaitForAsync(50, lifetime.Token);
        var afterFirst = leases.Started;

        // Act
        clock.Advance(options.ReconciliationInterval);
        _ = await clock.WaitForDelayAsync(lifetime.Token);
        await leases.WaitForAsync(100, lifetime.Token);
        var afterSecond = leases.Started;

        // Assert
        Assert.Equal(50, afterFirst);
        Assert.Equal(100, afterSecond);
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
    }

    /// <summary>The limit must allow at least one competition per reconciliation.</summary>
    [Fact]
    public async Task ShouldRejectConfigurationGivenNonPositiveAcquisitionLimit()
    {
        // Arrange
        var runner = new FleetPartitionRunner(new CountingLeaseCompetitor(), new SingleWorkerMembership());
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with { MaxAcquisitionsPerReconciliation = 0 };

        // Act
        var error = await Record.ExceptionAsync(() =>
            runner.RunAsync(["lease://portia/rate/p0"], (_, _) => Task.CompletedTask, options, TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(error);
    }

    // Counts competitions and holds each one until cancelled, as a lease that is never granted.
    sealed class CountingLeaseCompetitor : IPartitionLeaseCompetitor
    {
        int _started;

        public int Started => Volatile.Read(ref _started);

        public async Task WithLeaseAsync(
            string route,
            ulong ttlSecs,
            Func<CancellationToken, ValueTask> callback,
            LeaseExecutionOptions? options = null,
            CancellationToken ct = default
        )
        {
            _ = Interlocked.Increment(ref _started);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        public async Task WaitForAsync(int count, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));

            while (Started < count)
                await Task.Delay(10, deadline.Token);
        }
    }
}
