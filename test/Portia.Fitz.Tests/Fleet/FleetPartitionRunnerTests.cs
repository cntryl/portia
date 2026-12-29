using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Lease exclusion, cancellation, and backoff regressions using independent singleton inventories.
///     Fleet membership redistribution is covered by the public consumer and broker fleet tests.
/// </summary>
[Collection(TelemetryTestGroup.Name)]
public sealed class FleetPartitionRunnerTests
{
    /// <summary>Cold workers wait for membership to settle before starting partition competitions.</summary>
    [Fact]
    public async Task ShouldWaitForSettledMembershipGivenColdStart()
    {
        // Arrange
        const string partition = "lease://portia/fleet/cold-start";
        var clock = new ManualTestClock();
        var leases = new InMemoryLeaseClient();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership(), timeProvider: clock);
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ReconciliationInterval = TimeSpan.FromSeconds(1),
            MembershipSettleIntervals = 2
        };
        var run = runner.RunAsync([partition], (_, _) =>
        {
            entered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, stop.Token);
        }, options, stop.Token);

        // Act
        var firstDelay = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
        var firstIntervalAcquisitions = leases.Acquisitions.Count;
        clock.Advance(options.ReconciliationInterval);
        var secondDelay = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
        var secondIntervalAcquisitions = leases.Acquisitions.Count;
        clock.Advance(options.ReconciliationInterval);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        var acquisitionsAfterPlacement = leases.Acquisitions.ToArray();
        await stop.CancelAsync();
        await AwaitCancelled(run);

        // Assert
        Assert.Equal(options.ReconciliationInterval, firstDelay);
        Assert.Equal(options.ReconciliationInterval, secondDelay);
        Assert.Equal(0, firstIntervalAcquisitions);
        Assert.Equal(0, secondIntervalAcquisitions);
        Assert.Equal([partition], acquisitionsAfterPlacement);
    }

    /// <summary>Only competition before a grant is expected.</summary>
    [Theory]
    [InlineData(false, LogLevel.Debug)]
    [InlineData(true, LogLevel.Error)]
    public async Task ShouldDistinguishContentionGivenLeaseHeld(bool acquired, LogLevel expected)
    {
        // Arrange
        var log = new CapturingLogger<FleetPartitionRunner>();
        var clock = new ManualTestClock();
        var runner = new FleetPartitionRunner(new ContestedLease(acquired), new SingleWorkerMembership(), log, clock);
        using var stop = new CancellationTokenSource();
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30));

        // Act
        var execution = runner.RunAsync(["lease://portia/fleet/held"], (_, _) => throw Held(), options, stop.Token);

        while (await clock.WaitForDelayAsync(TestContext.Current.CancellationToken) == options.ReconciliationInterval)
            continue;

        await stop.CancelAsync();
        await AwaitCancelled(execution);

        // Assert
        Assert.Contains(log.Entries, entry => entry.Level == expected);
        Assert.Equal(acquired, log.Entries.Any(entry => entry.Level == LogLevel.Error));
    }

    static LeaseException Held() => new("Held", "HeldByOther", null, FitzErrorCodes.LeaseHeld);

    sealed class ContestedLease(bool acquired) : IPartitionLeaseCompetitor
    {
        public Task WithLeaseAsync(
            string route,
            ulong ttlSecs,
            Func<CancellationToken, ValueTask> callback,
            LeaseExecutionOptions? options = null,
            CancellationToken ct = default
        ) => acquired ? callback(ct).AsTask() : throw Held();
    }

    /// <summary>
    ///     A flat retry delay makes every worker in a fleet retry in lockstep, so a broker that just
    ///     failed is hit by the whole fleet again one second later. Successive acquisition failures
    ///     have to back off, and the delays carry jitter so recovery spreads the fleet out instead of
    ///     reproducing the burst that caused the outage.
    /// </summary>
    [Fact]
    public async Task ShouldBackOffProgressivelyGivenPartitionAcquisitionKeepsFailing()
    {
        // Arrange
        const string partition = "lease://portia/fleet/unreachable";
        var clock = new ManualTestClock();
        var runner = new FleetPartitionRunner(new AlwaysFailingLeaseCompetitor(), new SingleWorkerMembership(),
            timeProvider: clock);
        // Reconciliation schedules on the same clock, so it is pushed far enough out that every
        // delay observed below is a retry delay and nothing has to be told apart by its value.
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ReconciliationInterval = TimeSpan.FromMinutes(5)
        };
        using var lifetime = new CancellationTokenSource();
        var run = runner.RunAsync([partition], (_, _) => Task.CompletedTask, options, lifetime.Token);

        var delays = new List<TimeSpan>();

        while (delays.Count < 4)
        {
            var delay = await clock.WaitForDelayAsync(lifetime.Token);

            if (delay == options.ReconciliationInterval)
                continue;

            delays.Add(delay);
            clock.Advance(delay);
        }


        await lifetime.CancelAsync();

        // Act
        _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        // Assert
        Assert.All(delays, delay => Assert.InRange(delay, TimeSpan.Zero, FleetPartitionRunner.MaximumRetryBackoff));
        Assert.True(delays[3] > delays[0],
            $"Retry delays did not grow: {string.Join(", ", delays.Select(delay => delay.TotalSeconds))}");
    }

    /// <summary>A callback that ignores revocation faults the runner within the configured bound.</summary>
    [Fact]
    public async Task ShouldFaultRunnerGivenPartitionCallbackIgnoresCancellation()
    {
        // Arrange
        const string partition = "lease://portia/fleet/stuck";
        var logger = new CapturingLogger<FleetPartitionRunner>();
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), new SingleWorkerMembership(), logger);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = 0;
        using var listener = new MeterListener();

        // Act
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.worker.failure")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        // Assert
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            Assert.Equal(["portia.runner.name", "portia.stage"], tags.ToArray().Select(tag => tag.Key));
            _ = Interlocked.Increment(ref failures);
        });
        listener.Start();
        using var lifetime = new CancellationTokenSource();
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            PartitionStopTimeout = TimeSpan.FromMilliseconds(50)
        };
        var run = runner.RunAsync([partition], (_, _) =>
        {
            started.SetResult();
            return release.Task;
        }, options, lifetime.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        lifetime.Cancel();
        var exception = await Assert.ThrowsAsync<FleetPartitionTerminationTimeoutException>(() =>
            run.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        Assert.Equal([partition], exception.Partitions);
        Assert.Equal(options.PartitionStopTimeout, exception.Timeout);
        Assert.Equal(1, Volatile.Read(ref failures));
        var log = Assert.Single(logger.Entries, entry => entry.EventId.Id == 1101);
        Assert.Equal(LogLevel.Error, log.Level);
        Assert.Same(exception, log.Exception);
        Assert.DoesNotContain(partition, log.Message, StringComparison.Ordinal);
        release.SetResult();
    }

    /// <summary>A non-positive callback termination timeout is rejected before the runner starts.</summary>
    [Fact]
    public async Task ShouldRejectStopTimeoutGivenNonPositivePartitionStopTimeout()
    {
        // Arrange
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), new SingleWorkerMembership());

        // Act
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            PartitionStopTimeout = TimeSpan.Zero
        };

        // Assert
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            runner.RunAsync(["lease://portia/fleet/p"], (_, _) => Task.CompletedTask, options, TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     An interval longer than a timer can represent is rejected before the runner starts, instead of
    ///     failing inside the first reconciliation and tearing every partition down each cycle.
    /// </summary>
    /// <param name="reconciliation">Whether the oversized value is the reconciliation interval.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldRejectConfigurationGivenIntervalBeyondTimerRange(bool reconciliation)
    {
        // Arrange
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), new SingleWorkerMembership());
        var oversized = TimeSpan.FromDays(60);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ReconciliationInterval = reconciliation ? oversized : TimeSpan.FromSeconds(1),
            PartitionStopTimeout = reconciliation ? TimeSpan.FromSeconds(30) : oversized
        };

        // Act
        var exception = await Record.ExceptionAsync(() =>
            runner.RunAsync(["lease://portia/fleet/p"], (_, _) => Task.CompletedTask, options, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(exception);
    }

    /// <summary>
    ///     A terminal workload failure stays the reported cause when another partition then fails to stop
    ///     in time; the termination timeout is attached to it rather than replacing it.
    /// </summary>
    [Fact]
    public async Task ShouldKeepTerminalFailureGivenAnotherPartitionIgnoresCancellation()
    {
        // Arrange
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), new SingleWorkerMembership());
        var terminal = new WorkloadFailureException(new WorkloadIdentity("poison"), 2,
            new InvalidOperationException("bad event"));
        var stuckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ReconciliationInterval = TimeSpan.FromMilliseconds(10),
            PartitionStopTimeout = TimeSpan.FromMilliseconds(50)
        };

        // Act
        var exception = await Record.ExceptionAsync(() => runner.RunAsync(
            ["lease://portia/fleet/poison", "lease://portia/fleet/stuck"], async (partition, _) =>
            {
                if (partition.EndsWith("stuck", StringComparison.Ordinal))
                {
                    stuckStarted.SetResult();
                    await release.Task;
                    return;
                }

                await stuckStarted.Task;
                throw terminal;
            }, options, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        release.SetResult();

        // Assert
        Assert.Same(terminal, exception);
        _ = Assert.IsType<FleetPartitionTerminationTimeoutException>(terminal.Data["Portia.CleanupException"]);
    }

    /// <summary>Changing tenant partitions revoke only removed work and retain global ownership.</summary>
    [Fact]
    public async Task ShouldPreserveRetainedOwnershipGivenPartitionsChange()
    {
        // Arrange
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), new SingleWorkerMembership());
        string[] snapshot = ["lease://portia/work/global", "lease://portia/work/alpha"];
        var active = new ConcurrentDictionary<string, bool>();
        var starts = new ConcurrentDictionary<string, int>();
        using var lifetime = new CancellationTokenSource();

        // Act
        var run = runner.RunAsync(() => Volatile.Read(ref snapshot), async (route, ct) =>
            {
                _ = starts.AddOrUpdate(route, 1, (_, count) => count + 1);
                active[route] = true;

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    _ = active.TryRemove(route, out _);
                }
            },
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
            {
                ReconciliationInterval = TimeSpan.FromMilliseconds(10)
            }, lifetime.Token);

        // Assert
        try
        {
            await Wait(() => active.Count == 2);
            Volatile.Write(ref snapshot, ["lease://portia/work/global", "lease://portia/work/beta"]);
            await Wait(() =>
                active.ContainsKey("lease://portia/work/beta") && !active.ContainsKey("lease://portia/work/alpha"));
            Assert.Equal(1, starts["lease://portia/work/global"]);
        }
        finally
        {
            await lifetime.CancelAsync();
            await AwaitCancelled(run);
        }

        Assert.Empty(active);

        static async Task Wait(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            while (!condition())
                await Task.Delay(10, timeout.Token);
        }
    }

    /// <summary>
    ///     Regression test: a callback that returns quickly — by its own design, or because its
    ///     lease was lost — must not spin the competition loop with no backoff at all. An earlier
    ///     version of this class hammered the lease client fast enough, with no pause between
    ///     attempts, that it starved the process; this bounds how many times a fast-returning
    ///     callback's partition can possibly be re-acquired in a short window.
    /// </summary>
    [Fact]
    public async Task ShouldBackOffGivenCallbackReturningImmediately()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(["lease://portia/fleet/p"], (_, _) => Task.CompletedTask,
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)), cts.Token);

        await Task.Delay(300, TestContext.Current.CancellationToken);
        cts.Cancel();

        // Act
        await AwaitCancelled(run);

        // Assert
        Assert.True(leases.Acquisitions.Count <= 2,
            $"Expected at most 2 acquisitions in 300ms with a 1s backoff, got {leases.Acquisitions.Count}.");
    }

    /// <summary>
    ///     A callback that fails right after every grant rebuilds the whole shard each time, so its retries
    ///     back off. One that held the partition for a while made progress and starts over quickly.
    /// </summary>
    /// <param name="holds">Whether the callback runs for a while before it fails.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldBackOffByProgressGivenCallbackKeepsFailing(bool holds)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var held = TimeSpan.FromMinutes(2);
        var clock = new ManualTestClock();
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), new SingleWorkerMembership(), timeProvider: clock);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ReconciliationInterval = TimeSpan.FromMinutes(5)
        };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delays = new List<TimeSpan>();
        var run = runner.RunAsync(["lease://portia/fleet/failing"], async (_, _) =>
        {
            if (holds)
                await Task.Delay(held, clock, lifetime.Token);

            throw new InvalidOperationException("The shard could not start.");
        }, options, lifetime.Token);

        // Act
        while (delays.Count < 6)
        {
            var delay = await clock.WaitForDelayAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

            if (delay == options.ReconciliationInterval)
                continue;

            if (delay != held)
                delays.Add(delay);

            clock.Advance(delay);
        }

        await lifetime.CancelAsync();
        await AwaitCancelled(run);

        // Assert
        if (holds)
            Assert.All(delays, static delay => Assert.InRange(delay, TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        else
            Assert.InRange(delays[^1], TimeSpan.FromSeconds(15), FleetPartitionRunner.MaximumRetryBackoff);
    }

    /// <summary>A terminal hosted-workload fault crosses the fleet resilience boundary.</summary>
    [Fact]
    public async Task ShouldPropagateFailureGivenTerminalWorkloadFailure()
    {
        // Arrange
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), new SingleWorkerMembership());
        var terminal = new WorkloadFailureException(new WorkloadIdentity("poison"), 2,
            new InvalidOperationException("bad event"));

        // Act
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ReconciliationInterval = TimeSpan.FromMilliseconds(10)
        };

        // Assert
        var failure = await Assert.ThrowsAsync<WorkloadFailureException>(() => runner.RunAsync(
            ["lease://portia/fleet/poison"], (_, _) => throw terminal, options, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Same(terminal, failure);
    }

    /// <summary>
    ///     Verifies that a non-positive lease TTL is rejected up front with a clear error, rather
    ///     than surfacing later as an opaque overflow when converting to whole seconds.
    /// </summary>
    [Fact]
    public async Task ShouldRejectLeaseTtlGivenNonPositiveTtl()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();

        // Act
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());

        // Assert
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            runner.RunAsync(["lease://portia/fleet/p"], (_, _) => Task.CompletedTask,
                SingleWorkerMembership.Options(TimeSpan.Zero), TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Verifies that any partition route not shaped exactly like Fitz's required
    ///     <c>lease://{realm}/{area}/{resource}</c> is rejected up front, rather than failing every
    ///     single acquisition attempt forever with a silent per-attempt retry. A prefix check alone
    ///     (an earlier, incomplete version of this validation) still let a route with too few
    ///     segments, an empty segment, or a wildcard segment through — every one of those would still
    ///     have been rejected by a real broker on every single attempt, exactly the silent-forever-retry
    ///     case this validation exists to prevent, discovered only because a live broker actually
    ///     rejects a malformed route instead of this fake accepting anything.
    /// </summary>
    [Theory]
    [InlineData("portia/fleet/not-a-lease-route", "missing the scheme entirely")]
    [InlineData("lease://realm", "only one segment")]
    [InlineData("lease://realm/area", "only two segments")]
    [InlineData("lease://realm/area/resource/extra", "one segment too many")]
    [InlineData("lease://realm//resource", "an empty middle segment")]
    [InlineData("lease:///area/resource", "an empty leading segment")]
    [InlineData("lease://realm/area/", "an empty trailing segment")]
    [InlineData("lease://*/area/resource", "a wildcard realm segment")]
    [InlineData("lease://realm/area/*", "a wildcard resource segment")]
    [InlineData("lease://realm/area/**", "a recursive wildcard resource segment")]
    [InlineData("lease://realm/a*ea/resource", "a wildcard embedded in the area segment")]
    [InlineData("lease://realm/area/res*", "a wildcard embedded in the resource segment")]
    public async Task ShouldRejectRouteGivenMalformedPartitionRoute(string route, string reason)
    {
        // Arrange
        var leases = new InMemoryLeaseClient();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());

        // Bounds the call: proper validation throws synchronously, well within this — but if
        // validation is missing for this particular malformed shape, RunAsync instead returns a
        // genuinely running (and, against this fake, endlessly "succeeding") task rather than
        // ever throwing, so this keeps that failure mode a clean, fast assertion failure instead
        // of hanging the test host waiting on a task that would otherwise never complete.
        // Act
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        // Assert
        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            runner.RunAsync([route], (_, _) => Task.CompletedTask,
                SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)), cts.Token));
        Assert.Contains("lease://{realm}/{area}/{resource}", exception.Message, StringComparison.Ordinal);
        _ = reason;
    }

    /// <summary>
    ///     Verifies that a properly-shaped route — the thing every other test in this class already
    ///     relies on working — is still accepted, so the stricter validation above hasn't become
    ///     overzealous.
    /// </summary>
    [Fact]
    public async Task ShouldAcceptRouteGivenWellFormedPartitionRoute()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        using var cts = new CancellationTokenSource();

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            var run = runner.RunAsync(
                ["lease://portia/fleet/well-formed"],
                (_, ct) => RunUntilCancelled("lease://portia/fleet/well-formed",
                    new ConcurrentDictionary<string, bool>(),
                    ct),
                SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)),
                cts.Token);

            await WaitUntil(() => leases.Acquisitions.Count == 1);
            cts.Cancel();
            await AwaitCancelled(run);
        });

        // Assert
        Assert.Null(exception);
    }

    /// <summary>
    ///     Verifies that a duplicate partition key is rejected up front, rather than silently
    ///     leaving one of the two competition loops permanently blocked on a route this same
    ///     process already holds — nothing in that process would ever release it.
    /// </summary>
    [Fact]
    public async Task ShouldRejectPartitionsGivenDuplicatePartitionKeys()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();

        // Act
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());

        // Assert
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            runner.RunAsync(["lease://portia/fleet/p", "lease://portia/fleet/p"], (_, _) => Task.CompletedTask,
                SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Verifies that a failure to even acquire a partition's lease (contention still in
    ///     progress, no callback ever ran) is reported with a distinctly different fault reason
    ///     than a callback that acquired the lease and then failed on its own — conflating the two
    ///     would make routine, expected contention look identical to a genuine bug every time it's
    ///     observed.
    /// </summary>
    [Fact]
    public async Task ShouldReportDifferentFaultReasonGivenFailedAcquisitionVersusFailedCallback()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var failures = new ConcurrentBag<KeyValuePair<string, object?>[]>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.worker.failure")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => failures.Add(tags.ToArray()));
        listener.Start();
        using var cts = new CancellationTokenSource();

        leases.FailNextAcquisition("lease://portia/fleet/never-acquired");

        var run = runner.RunAsync(
            ["lease://portia/fleet/never-acquired", "lease://portia/fleet/acquired-then-fails"],
            (partition, _) => partition == "lease://portia/fleet/acquired-then-fails"
                ? throw new InvalidOperationException("callback failure")
                : Task.CompletedTask,
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)),
            cts.Token);

        await WaitUntil(() => failures.Count >= 2);

        cts.Cancel();

        // Act
        await AwaitCancelled(run);

        // Assert
        Assert.All(failures, tags =>
        {
            Assert.Equal(["portia.runner.name", "portia.stage"], tags.Select(tag => tag.Key));
            Assert.DoesNotContain(tags,
                tag => (tag.Value as string)?.Contains("lease://", StringComparison.Ordinal) == true);
        });
        Assert.Contains(failures, tags => Equals(tags[1].Value, "acquisition"));
        Assert.Contains(failures, tags => Equals(tags[1].Value, "workload"));
    }

    /// <summary>
    ///     Verifies that a single worker with no competition simply acquires and holds every
    ///     partition it's given.
    /// </summary>
    [Fact]
    public async Task ShouldAcquireEveryPartitionGivenNoContestingWorker()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var held = new ConcurrentDictionary<string, bool>();
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(
            ["lease://portia/fleet/partition-a", "lease://portia/fleet/partition-b"],
            (partition, ct) => RunUntilCancelled(partition, held, ct),
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)),
            cts.Token);

        await WaitUntil(() => held.Count == 2);
        cts.Cancel();

        // Act
        await AwaitCancelled(run);

        // Assert
        Assert.True(held["lease://portia/fleet/partition-a"]);
        Assert.True(held["lease://portia/fleet/partition-b"]);
    }

    /// <summary>
    ///     Verifies the core contention guarantee: when two workers compete for the same single
    ///     partition, only one of them ever holds it — the second stays blocked, never running its
    ///     callback concurrently with the first.
    /// </summary>
    [Fact]
    public async Task ShouldGrantPartitionToExactlyOneWorkerGivenCompetingWorkers()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();
        var runnerA = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var runnerB = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var concurrentHolders = 0;
        var maxObservedConcurrentHolders = 0;
        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();

        async Task OnAcquired(string partition, CancellationToken ct)
        {
            var concurrent = Interlocked.Increment(ref concurrentHolders);
            InterlockedMax(ref maxObservedConcurrentHolders, concurrent);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected — this worker is being asked to stop holding the partition.
            }
            finally
            {
                _ = Interlocked.Decrement(ref concurrentHolders);
            }
        }

        var runA = runnerA.RunAsync(["lease://portia/fleet/shared-partition"], OnAcquired,
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)), ctsA.Token);
        var runB = runnerB.RunAsync(["lease://portia/fleet/shared-partition"], OnAcquired,
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)), ctsB.Token);

        await WaitUntil(() => leases.Acquisitions.Count >= 1);
        // Give the loser a real chance to have (incorrectly) run concurrently, if the
        // implementation had a bug — not just an immediate race with the winner's own start.
        await Task.Delay(50, TestContext.Current.CancellationToken);

        ctsA.Cancel();
        ctsB.Cancel();
        await AwaitCancelled(runA);

        // Act
        await AwaitCancelled(runB);

        // Assert
        Assert.Equal(1, maxObservedConcurrentHolders);
    }

    /// <summary>
    ///     The key minimal-shuffle guarantee: when a worker holding one partition stops, only that
    ///     partition moves to another worker — a second partition already stably held elsewhere is
    ///     never interrupted, restarted, or even briefly re-contended.
    /// </summary>
    [Fact]
    public async Task ShouldOnlyMoveReleasedPartitionGivenWorkerStops()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();
        var runnerA = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var runnerB = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var stablePartitionRestarts = new int[1];
        var movedPartitionAcquisitions = new ConcurrentBag<string>();
        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();

        // Worker A holds both partitions initially (B starts later, contesting only one of them)
        // — so "lease://portia/fleet/stable-partition" is never contested by B at all, and must never restart because
        // of anything that happens to "lease://portia/fleet/moving-partition".
        var runA = runnerA.RunAsync(
            ["lease://portia/fleet/stable-partition", "lease://portia/fleet/moving-partition"],
            (partition, ct) => partition switch
            {
                "lease://portia/fleet/stable-partition" => CountRestartsUntilCancelled(stablePartitionRestarts, ct),
                _ => RunUntilCancelledRecordingAcquisition(partition, movedPartitionAcquisitions, ct)
            },
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)),
            ctsA.Token);

        await WaitUntil(() => leases.Acquisitions.Count >= 2);

        // Worker B only ever contests "lease://portia/fleet/moving-partition" — it should never even attempt
        // "lease://portia/fleet/stable-partition".
        var runB = runnerB.RunAsync(
            ["lease://portia/fleet/moving-partition"],
            (partition, ct) => RunUntilCancelledRecordingAcquisition(partition, movedPartitionAcquisitions, ct),
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)),
            ctsB.Token);

        // Worker A gives up "lease://portia/fleet/moving-partition" only (simulated here as a full worker shutdown,
        // the simplest case — real deployments would cancel just that one partition's token).
        ctsA.Cancel();
        await AwaitCancelled(runA);

        await WaitUntil(() => movedPartitionAcquisitions.Count(p => p == "lease://portia/fleet/moving-partition") >= 2);

        ctsB.Cancel();

        // Act
        await AwaitCancelled(runB);

        // Assert
        Assert.Equal(1, stablePartitionRestarts[0]);
        Assert.Equal(2, movedPartitionAcquisitions.Count(p => p == "lease://portia/fleet/moving-partition"));
    }

    static async Task RunUntilCancelled(string partition, ConcurrentDictionary<string, bool> held, CancellationToken ct)
    {
        held[partition] = true;

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected — the run is being cancelled.
        }
    }

    static async Task RunUntilCancelledRecordingAcquisition(
        string partition,
        ConcurrentBag<string> acquisitions,
        CancellationToken ct
    )
    {
        acquisitions.Add(partition);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected — the run is being cancelled.
        }
    }

    static async Task CountRestartsUntilCancelled(int[] counter, CancellationToken ct)
    {
        _ = Interlocked.Increment(ref counter[0]);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected — the run is being cancelled.
        }
    }

    static void InterlockedMax(ref int target, int candidate)
    {
        int initial;

        do
        {
            initial = target;

            if (candidate <= initial)
            {
                return;
            }
        } while (Interlocked.CompareExchange(ref target, candidate, initial) != initial);
    }

    static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);

        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.True(condition());
    }

    static async Task AwaitCancelled(Task run)
    {
        try
        {
            await run;
        }
        catch (OperationCanceledException)
        {
            // Expected from Task.WhenAll when a competing partition's own token was cancelled.
        }
    }

}
