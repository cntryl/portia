using System.Collections.Concurrent;

namespace Cntryl.Portia;

/// <summary>Membership settling protects healthy leases from short-lived inventory changes.</summary>
public sealed class FleetMembershipSettlingTests
{
    /// <summary>A grant that races an inventory outage waits for membership before starting work.</summary>
    [Fact]
    public async Task ShouldDeferLateGrantGivenUnavailableInventory()
    {
        // Arrange
        const string selector = "lease://fleet/members/*";
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var membership = new MutableMembership(selector, "worker-a");
        var leases = new FleetAcquisitionRateTests.ControlledLeaseCompetitor();
        var runner = new FleetPartitionRunner(leases, membership, timeProvider: clock);
        var options = new FleetRunOptions
        {
            MembershipSelector = selector,
            WorkerId = "worker-a",
            MembershipSettleIntervals = 0
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = new CancellationTokenSource();
        var run = runner.RunAsync(["lease://fleet/work/a"], (_, token) =>
        {
            started.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, options, lifetime.Token);
        await leases.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        _ = await clock.WaitForDelayAsync(ct);
        membership.SetReady(false);

        // Act
        bool startedDuringOutage;

        try
        {
            leases.Grant.SetResult();
            await leases.Granted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            startedDuringOutage = started.Task.IsCompleted;
            membership.SetReady(true);
            clock.Advance(options.ReconciliationInterval);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.False(startedDuringOutage);
        Assert.True(started.Task.IsCompletedSuccessfully);
        Assert.False(leases.SecondStarted.Task.IsCompleted);
    }

    /// <summary>A late grant cannot start work after confirmed membership loss excludes the worker.</summary>
    [Fact]
    public async Task ShouldRejectLateGrantGivenConfirmedMembershipLoss()
    {
        // Arrange
        const string selector = "lease://fleet/members/*";
        var ct = TestContext.Current.CancellationToken;
        await using var membership = new MutableMembership(selector, "worker-a");
        var leases = new FleetAcquisitionRateTests.ControlledLeaseCompetitor();
        var runner = new FleetPartitionRunner(leases, membership);
        var callbackStarted = 0;
        using var lifetime = new CancellationTokenSource();
        var options = new FleetRunOptions
        {
            MembershipSelector = selector,
            WorkerId = "worker-a",
            MembershipSettleIntervals = 0,
            ReconciliationInterval = TimeSpan.FromMilliseconds(20)
        };
        var run = runner.RunAsync(["lease://fleet/work/a"], (_, _) =>
        {
            _ = Interlocked.Increment(ref callbackStarted);
            return Task.CompletedTask;
        }, options, lifetime.Token);

        // Act
        await leases.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        try
        {
            membership.SetWorkers("worker-b");
            leases.Grant.SetResult();
            await leases.Granted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.Equal(0, Volatile.Read(ref callbackStarted));
    }

    /// <summary>Withdrawing work is mandatory even during membership settling or an inventory outage.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldRevokeAllWithdrawnPartitionsGivenOneVoluntaryReleaseSlot(bool available)
    {
        // Arrange
        const string selector = "lease://fleet/members/*";
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var membership = new MutableMembership(selector, "worker-a");
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), membership, timeProvider: clock);
        var options = new FleetRunOptions
        {
            MembershipSelector = selector,
            WorkerId = "worker-a",
            MaxVoluntaryReleasesPerReconciliation = 1
        };
        string[] current = ["lease://fleet/work/a", "lease://fleet/work/b", "lease://fleet/work/c"];
        var active = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = new CancellationTokenSource();
        var run = runner.RunAsync(() => Volatile.Read(ref current), async (route, token) =>
        {
            active[route] = 0;

            if (active.Count == 3)
                started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                _ = active.TryRemove(route, out _);
            }
        }, options, lifetime.Token);
        clock.Advance(await clock.WaitForDelayAsync(ct));
        clock.Advance(await clock.WaitForDelayAsync(ct));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        _ = await clock.WaitForDelayAsync(ct);

        // Act
        string[] retained;

        try
        {
            membership.SetWorkers("worker-a", "worker-b");
            membership.SetReady(available);
            Volatile.Write(ref current, ["lease://fleet/work/c"]);
            clock.Advance(options.ReconciliationInterval);

            while (await clock.WaitForDelayAsync(ct) != options.ReconciliationInterval)
                continue;

            retained = [.. active.Keys];
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.Equal(["lease://fleet/work/c"], retained);
    }

    /// <summary>With grace disabled the surviving worker fills vacancies on the departure reconciliation.</summary>
    [Fact]
    public async Task ShouldTakeOverImmediatelyGivenZeroGraceAndNonzeroJoinSettling()
    {
        // Arrange
        const string selector = "lease://fleet/members/*";
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var membership = new MutableMembership(selector, "worker-a", "worker-b");
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), membership, timeProvider: clock);
        var options = new FleetRunOptions
        {
            MembershipSelector = selector,
            WorkerId = "worker-a",
            TakeoverGraceIntervals = 0
        };
        var partitions = Enumerable.Range(0, 32).Select(index => $"lease://fleet/work/{index}").ToArray();
        var covered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        using var lifetime = new CancellationTokenSource();
        var run = runner.RunAsync(partitions, (_, token) =>
        {
            if (Interlocked.Increment(ref count) == partitions.Length)
                covered.TrySetResult();

            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, options, lifetime.Token);
        clock.Advance(await clock.WaitForDelayAsync(ct));
        clock.Advance(await clock.WaitForDelayAsync(ct));
        _ = await clock.WaitForDelayAsync(ct);

        // Act
        Exception? failure;

        try
        {
            membership.SetWorkers("worker-a");
            clock.Advance(options.ReconciliationInterval);
            failure = await Record.ExceptionAsync(() => covered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct));
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.Null(failure);
        Assert.Equal(partitions.Length, count);
    }

    /// <summary>A ready inventory excluding this worker ends all its callbacks before peer takeover.</summary>
    [Fact]
    public async Task ShouldCancelEveryCallbackGivenConfirmedLocalMembershipLoss()
    {
        // Arrange
        const string worker = "worker-a";
        const string selector = "lease://fleet/members/*";
        var interval = TimeSpan.FromMilliseconds(100);
        var clock = new ManualTestClock();
        await using var membership = new MutableMembership(selector, worker);
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), membership, timeProvider: clock);
        var partitions = Enumerable.Range(0, 2).Select(index => $"lease://fleet/work/{index}").ToArray();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var stops = 0;
        using var lifetime = new CancellationTokenSource();
        var ct = TestContext.Current.CancellationToken;
        var run = runner.RunAsync(partitions, async (_, token) =>
        {
            if (Interlocked.Increment(ref starts) == partitions.Length)
                started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                if (Interlocked.Increment(ref stops) == partitions.Length)
                    stopped.TrySetResult();
            }
        }, new FleetRunOptions
        {
            MembershipSelector = selector,
            WorkerId = worker,
            ReconciliationInterval = interval,
            MembershipSettleIntervals = 0,
            TakeoverGraceIntervals = 20,
            MaxVoluntaryReleasesPerReconciliation = 1
        }, lifetime.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        _ = await clock.WaitForDelayAsync(ct);

        // Act
        Exception? failure;

        try
        {
            membership.SetWorkers("worker-b");
            clock.Advance(interval);
            failure = await Record.ExceptionAsync(() => stopped.Task.WaitAsync(TimeSpan.FromSeconds(1), ct));
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.Null(failure);
        Assert.Equal(partitions.Length, stops);
    }

    /// <summary>A join that disappears before settling leaves every current grant and callback in place.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldKeepHealthyAssignmentsGivenBriefJoin(bool interruptInventory)
    {
        // Arrange
        const string worker = "worker-a";
        var interval = TimeSpan.FromMilliseconds(100);
        var clock = new ManualTestClock();
        await using var membership = new MutableMembership("lease://fleet/members/*", worker);
        var leases = new InMemoryLeaseClient();
        var runner = new FleetPartitionRunner(leases, membership, timeProvider: clock);
        var partitions = Enumerable.Range(0, 64).Select(index => $"lease://fleet/work/{index}").ToArray();
        var starts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var stops = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var observedIntervals = new List<TimeSpan>();
        var grantsBeforeJoin = 0;
        var startsBeforeJoin = 0;
        var grantsAfterBriefJoin = 0;
        var startsAfterBriefJoin = 0;
        var stopsAfterBriefJoin = 0;
        using var lifetime = new CancellationTokenSource();
        var options = new FleetRunOptions
        {
            MembershipSelector = "lease://fleet/members/*",
            WorkerId = worker,
            ReconciliationInterval = interval,
            MembershipSettleIntervals = 2,
            TakeoverGraceIntervals = 2
        };
        var run = runner.RunAsync(partitions, async (partition, ct) =>
        {
            _ = starts.AddOrUpdate(partition, 1, static (_, count) => count + 1);

            if (Interlocked.Increment(ref started) == partitions.Length)
                allStarted.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _ = stops.AddOrUpdate(partition, 1, static (_, count) => count + 1);
            }
        }, options, lifetime.Token);

        async Task TickAsync()
        {
            observedIntervals.Add(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
            clock.Advance(interval);
        }

        // Act
        try
        {
            await TickAsync();
            await TickAsync();
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            grantsBeforeJoin = leases.Acquisitions.Count;
            startsBeforeJoin = starts.Count;

            membership.SetWorkers(worker, "worker-b");
            await TickAsync();
            observedIntervals.Add(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));

            if (interruptInventory)
            {
                membership.SetReady(false);
                clock.Advance(interval);
                observedIntervals.Add(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
                membership.SetReady(true);
                clock.Advance(interval);
                observedIntervals.Add(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
            }

            membership.SetWorkers(worker);
            clock.Advance(interval);
            observedIntervals.Add(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
            grantsAfterBriefJoin = leases.Acquisitions.Count;
            startsAfterBriefJoin = starts.Count;
            stopsAfterBriefJoin = stops.Count;
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(partitions.Length, grantsBeforeJoin);
        Assert.Equal(partitions.Length, startsBeforeJoin);
        Assert.Equal(partitions.Length, grantsAfterBriefJoin);
        Assert.Equal(partitions.Length, startsAfterBriefJoin);
        Assert.Equal(0, stopsAfterBriefJoin);
        Assert.All(observedIntervals, actual => Assert.Equal(interval, actual));
    }

    /// <summary>A brief unavailable coordination snapshot preserves active callbacks and lease grants.</summary>
    [Fact]
    public async Task ShouldPreserveAssignmentsGivenBriefCoordinationInterruption()
    {
        // Arrange
        const string worker = "worker-a";
        var interval = TimeSpan.FromMilliseconds(100);
        var clock = new ManualTestClock();
        await using var membership = new MutableMembership("lease://fleet/members/*", worker);
        var leases = new InMemoryLeaseClient();
        var runner = new FleetPartitionRunner(leases, membership, timeProvider: clock);
        var partitions = Enumerable.Range(0, 32).Select(index => $"lease://fleet/work/{index}").ToArray();
        var active = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var stopped = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        string[] grantsBeforeInterruption = [];
        string[] grantsAfterRecovery = [];
        string[] stopsAfterRecovery = [];
        var activeAfterRecovery = 0;
        var observedIntervals = new List<TimeSpan>();
        using var lifetime = new CancellationTokenSource();
        var options = new FleetRunOptions
        {
            MembershipSelector = "lease://fleet/members/*",
            WorkerId = worker,
            ReconciliationInterval = interval,
            MembershipSettleIntervals = 2,
            TakeoverGraceIntervals = 2
        };
        var run = runner.RunAsync(partitions, async (partition, ct) =>
        {
            active[partition] = 0;

            if (Interlocked.Increment(ref started) == partitions.Length)
                allStarted.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                _ = active.TryRemove(partition, out _);
                stopped[partition] = 0;
            }
        }, options, lifetime.Token);

        async Task TickAsync()
        {
            observedIntervals.Add(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
            clock.Advance(interval);
        }

        // Act
        try
        {
            for (var attempt = 0; attempt < options.MembershipSettleIntervals; attempt++)
                await TickAsync();

            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            grantsBeforeInterruption = Acquisitions(leases);
            membership.SetReady(false);
            await TickAsync();
            await TickAsync();
            activeAfterRecovery = active.Count;
            stopsAfterRecovery = [.. stopped.Keys];
            grantsAfterRecovery = Acquisitions(leases);
            membership.SetReady(true);
            await TickAsync();
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(partitions.Length, activeAfterRecovery);
        Assert.Empty(stopsAfterRecovery);
        Assert.Equal(grantsBeforeInterruption, grantsAfterRecovery);
        Assert.All(observedIntervals, actual => Assert.Equal(interval, actual));
    }

    /// <summary>Three workers place 256 cold-start shards once, then a sustained join moves bounded groups.</summary>
    [Fact]
    public async Task ShouldPlaceColdFleetOnceAndBoundSustainedJoinGivenThreeWorkers()
    {
        // Arrange
        const string selector = "lease://fleet/members/*";
        var interval = TimeSpan.FromMilliseconds(100);
        var initialWorkers = new[] { "worker-a", "worker-b", "worker-c" };
        await using var membership = new MutableMembership(selector, initialWorkers[0]);
        var leases = new InMemoryLeaseClient();
        var partitions = Enumerable.Range(0, 256).Select(index => $"lease://fleet/work/{index}").ToArray();
        string[] finalWorkers = [.. initialWorkers, "worker-d"];
        var assignments = new FleetAssignmentCache();
        var expectedOwners = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var worker in finalWorkers)
        {
            foreach (var partition in assignments.GetAssignments(partitions, finalWorkers, worker))
                expectedOwners.Add(partition, worker);
        }

        var active = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var starts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var stops = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var lifetime = new CancellationTokenSource();
        var runs = new List<Task>();
        string[] coldAcquisitions = [];
        var originalOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        var firstTransferStops = new Dictionary<string, int>(StringComparer.Ordinal);
        var finalOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        var options = new FleetRunOptions
        {
            MembershipSelector = selector,
            ReconciliationInterval = interval,
            MembershipSettleIntervals = 2,
            TakeoverGraceIntervals = 2,
            MaxVoluntaryReleasesPerReconciliation = 16
        };

        void StartWorker(string id)
        {
            var runner = new FleetPartitionRunner(leases, membership);
            runs.Add(runner.RunAsync(partitions, async (partition, ct) =>
            {
                if (!active.TryAdd(partition, id))
                    throw new InvalidOperationException($"Partition '{partition}' had two active callbacks.");

                _ = starts.AddOrUpdate(partition, 1, static (_, count) => count + 1);

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    _ = active.TryRemove(new KeyValuePair<string, string>(partition, id));
                    _ = stops.AddOrUpdate(id, 1, static (_, count) => count + 1);
                }
            }, options with { WorkerId = id }, lifetime.Token));
        }

        // Act
        try
        {
            foreach (var id in initialWorkers)
                StartWorker(id);

            await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.Current.CancellationToken);
            membership.SetWorkers(initialWorkers);
            await Wait(() => active.Count == partitions.Length);
            coldAcquisitions = Acquisitions(leases);
            originalOwners = active.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            membership.SetWorkers([.. initialWorkers, "worker-d"]);
            StartWorker("worker-d");
            await Wait(() => active.Values.Contains("worker-d", StringComparer.Ordinal));
            firstTransferStops = stops.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            await Wait(() => active.Count == partitions.Length && partitions.All(partition =>
                active.TryGetValue(partition, out var owner) && owner == expectedOwners[partition]));
            finalOwners = active.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        }
        finally
        {
            await lifetime.CancelAsync();
            await Task.WhenAll(runs.Select(AwaitCancelled));
            lifetime.Dispose();
        }

        // Assert
        Assert.Equal(partitions.Length, coldAcquisitions.Length);
        Assert.Equal(partitions.Length, coldAcquisitions.Distinct(StringComparer.Ordinal).Count());
        Assert.All(initialWorkers, worker => Assert.InRange(firstTransferStops.GetValueOrDefault(worker), 0, 16));

        Assert.Equal(partitions.Length, expectedOwners.Count);

        foreach (var partition in partitions)
        {
            Assert.Equal(expectedOwners[partition], finalOwners.GetValueOrDefault(partition));
            Assert.Equal(originalOwners[partition] == expectedOwners[partition] ? 1 : 2, starts[partition]);
        }

        Assert.Contains("worker-d", expectedOwners.Values);

        static async Task Wait(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            while (!condition())
                await Task.Delay(5, timeout.Token);
        }

        static async Task AwaitCancelled(Task run)
        {
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    static string[] Acquisitions(InMemoryLeaseClient leases)
    {
        lock (leases.Acquisitions)
            return [.. leases.Acquisitions];
    }

    sealed class MutableMembership(string selector, params string[] initialWorkers) : IFleetMembership, IAsyncDisposable
    {
        readonly Observer _observer = new(selector, initialWorkers);

        public Task RunAsync(
            FleetRunOptions options,
            Func<ILeaseInventoryObserver, CancellationToken, Task> callback,
            CancellationToken ct = default
        ) => callback(_observer, ct);

        internal void SetWorkers(params string[] workers) => _observer.SetWorkers(workers);

        internal void SetReady(bool ready) => _observer.SetReady(ready);

        public ValueTask DisposeAsync() => _observer.DisposeAsync();
    }

    sealed class Observer(string selector, string[] workers) : ILeaseInventoryObserver
    {
        readonly Lock _gate = new();
        IReadOnlyDictionary<string, LeaseListItem> _view = BuildView(selector, workers);
        int _ready = 1;

        public bool IsReady => Volatile.Read(ref _ready) != 0;

        public IReadOnlyDictionary<string, LeaseListItem> View
        {
            get
            {
                lock (_gate)
                    return _view;
            }
        }

        public IAsyncEnumerable<LeaseInventoryUpdate> Updates => throw new NotSupportedException();

        internal void SetWorkers(string[] values)
        {
            lock (_gate)
                _view = BuildView(selector, values);
        }

        internal void SetReady(bool ready) => Volatile.Write(ref _ready, ready ? 1 : 0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        static Dictionary<string, LeaseListItem> BuildView(string prefix, IEnumerable<string> values) =>
            values.ToDictionary(worker => prefix[..^1] + worker,
                route => new LeaseListItem(route, "owner", 1, DateTimeOffset.UnixEpoch,
                    TimeSpan.FromSeconds(30), 0), StringComparer.Ordinal);
    }
}
