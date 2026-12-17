using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Cntryl.Portia;

/// <summary>New partition competitions are spread over reconciliations instead of starting in one burst.</summary>
[Collection(TelemetryTestGroup.Name)]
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
            MaxAcquisitionsPerReconciliation = 50,
            MaxConcurrentAcquisitions = 120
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

    /// <summary>An acquired partition returns its request slot while retaining its lease.</summary>
    [Fact]
    public async Task ShouldAdmitNextAcquisitionGivenAnExistingLeaseIsHeld()
    {
        // Arrange
        var leases = new ControlledLeaseCompetitor();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with { MaxConcurrentAcquisitions = 1 };
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var fleet = runner.RunAsync(["lease://portia/rate/p0", "lease://portia/rate/p1"], (partition, token) =>
        {
            _ = running.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, options, lifetime.Token);
        bool attemptedWhilePending;

        try
        {
            await leases.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            attemptedWhilePending = await Task.WhenAny(leases.SecondStarted.Task, Task.Delay(TimeSpan.FromSeconds(1), ct)) ==
                                    leases.SecondStarted.Task;
            leases.Grant.SetResult();
            await Task.WhenAll(running.Task, leases.SecondStarted.Task).WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            await fleet.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.False(attemptedWhilePending);
    }

    /// <summary>Lease telemetry starts at the broker grant and settles when the held callback ends.</summary>
    [Fact]
    public async Task ShouldRecordConfirmedLeaseLifecycleGivenDelayedGrant()
    {
        // Arrange
        var outcomes = new ConcurrentQueue<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName
                    && instrument.Name == "portia.fleet.lease.event")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "portia.outcome" && tag.Value is string outcome)
                    outcomes.Enqueue(outcome);
            }
        });
        listener.Start();
        var leases = new ControlledLeaseCompetitor();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with { MaxConcurrentAcquisitions = 1 };
        var fleet = runner.RunAsync(["lease://portia/rate/p0"], async (_, token) =>
        {
            callbackStarted.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The competitor can complete its release after the callback drains.
            }
        }, options, lifetime.Token);

        // Act
        await leases.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var outcomesBeforeGrant = outcomes.ToArray();
        leases.Grant.SetResult();
        await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var outcomesAfterGrant = outcomes.ToArray();
        await lifetime.CancelAsync();
        await fleet.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(outcomesBeforeGrant);
        Assert.Equal(["granted"], outcomesAfterGrant);
        Assert.Equal(["granted", "released"], outcomes.ToArray());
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

    internal sealed class ControlledLeaseCompetitor : IPartitionLeaseCompetitor
    {
        int _attempts;

        internal TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Grant { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WithLeaseAsync(
            string route,
            ulong ttlSecs,
            Func<CancellationToken, ValueTask> callback,
            LeaseExecutionOptions? options = null,
            CancellationToken ct = default
        )
        {
            if (Interlocked.Increment(ref _attempts) == 1)
                FirstStarted.SetResult();
            else
                SecondStarted.SetResult();

            await Grant.Task.WaitAsync(ct);
            var work = callback(ct);
            Granted.TrySetResult();
            await work;
        }
    }
}
