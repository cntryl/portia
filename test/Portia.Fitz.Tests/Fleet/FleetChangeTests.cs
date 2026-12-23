using System.Collections.Concurrent;

namespace Cntryl.Portia;

/// <summary>Work keeps moving while other parts of the fleet are unsettled, slow to stop, or still holding a lease.</summary>
public sealed class FleetChangeTests
{
    const string Selector = "lease://fleet/members/*";
    static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    static readonly string[] Partitions = [.. Enumerable.Range(0, 64).Select(index => $"lease://fleet/work/{index}")];

    /// <summary>A worker that never stays up cannot hold back placement, takeover, or a join by a healthy worker.</summary>
    [Theory]
    [InlineData("cold start")]
    [InlineData("departure")]
    [InlineData("join")]
    [InlineData("crash loop")]
    [InlineData("crash loop between snapshots")]
    public async Task ShouldSettleHealthyWorkersGivenAnotherWorkerKeepsRestarting(string change)
    {
        // Arrange
        string[] before = change is "cold start" or "join" ? ["worker-a"] : ["worker-a", "worker-b"];
        string[] after = change == "join" ? ["worker-a", "worker-b"] : ["worker-a"];
        await using var fleet = new Fleet(before);
        var expected = Assigned(after);

        if (change != "cold start")
        {
            await fleet.TickAsync(2);
            await fleet.WaitForAsync(Assigned(before));
        }

        // Act
        for (var restart = 0; restart < 8; restart++)
        {
            // A crash loop keeps its identity, and only its lease shows a restart that no snapshot caught.
            if (change == "crash loop between snapshots")
                fleet.Membership.Restart("worker-b");
            else if (change == "crash loop")
                fleet.Membership.SetWorkers(restart % 2 == 0 ? after : [.. after, "worker-b"]);
            else
                fleet.Membership.SetWorkers([.. after, $"restarting-{restart}"]);

            await fleet.TickAsync();
        }

        var held = await fleet.WaitForAsync(expected);

        // Assert
        Assert.Equal(expected, held);
    }

    /// <summary>A worker that restarts once keeps its place, so its work returns to it without moving.</summary>
    [Fact]
    public async Task ShouldKeepPlacementGivenWorkerRestartsOnce()
    {
        // Arrange
        await using var fleet = new Fleet(["worker-a", "worker-b"]);
        var expected = Assigned(["worker-a", "worker-b"]);
        await fleet.TickAsync(2);
        await fleet.WaitForAsync(expected);

        // Act
        fleet.Membership.Restart("worker-b");
        await fleet.TickAsync(6);
        var held = await fleet.WaitForAsync(expected);

        // Assert
        Assert.Equal(expected, held);
        Assert.Equal(expected, fleet.Starts.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>A replacement that arrives during takeover grace receives the work directly, in one move.</summary>
    [Fact]
    public async Task ShouldMoveWorkOnceGivenReplacementArrivesDuringTakeoverGrace()
    {
        // Arrange
        await using var fleet = new Fleet(["worker-a", "worker-b"]);
        await fleet.TickAsync(2);
        await fleet.WaitForAsync(Assigned(["worker-a", "worker-b"]));
        var expected = Assigned(["worker-a", "worker-c"]);

        // Act
        fleet.Membership.SetWorkers("worker-a");
        await fleet.TickAsync();
        fleet.Membership.SetWorkers("worker-a", "worker-c");
        await fleet.TickAsync(6);
        var held = await fleet.WaitForAsync(expected);

        // Assert
        Assert.Equal(expected, held);
        Assert.Empty(fleet.Starts.Keys.Except(Assigned(["worker-a", "worker-b"])).Except(expected));
    }

    /// <summary>One partition that is slow to stop does not hold up the worker's other releases.</summary>
    [Fact]
    public async Task ShouldKeepReleasingGivenOnePartitionStopsSlowly()
    {
        // Arrange
        await using var fleet = new Fleet(["worker-a"], releases: 4);
        await fleet.TickAsync(2);
        await fleet.WaitForAsync(Assigned(["worker-a"]));
        var retained = Assigned(["worker-a", "worker-b"]);
        var slow = Partitions.Except(retained).Order(StringComparer.Ordinal).First();
        fleet.Block(slow);
        string[] expected = [.. retained.Append(slow).Order(StringComparer.Ordinal)];

        // Act
        fleet.Membership.SetWorkers("worker-a", "worker-b");
        var error = await Record.ExceptionAsync(() => fleet.TickAsync(14));
        var held = await fleet.WaitForAsync(expected);

        // Assert
        Assert.Null(error);
        Assert.Equal(expected, held);
    }

    /// <summary>A new owner that leaves again receives nothing more, so its share is not left without an owner.</summary>
    [Fact]
    public async Task ShouldStopReleasingGivenNewOwnerLeaves()
    {
        // Arrange
        await using var fleet = new Fleet(["worker-a"], releases: 4);
        await fleet.TickAsync(2);
        await fleet.WaitForAsync(Assigned(["worker-a"]));
        string[] released = [.. Partitions.Except(Assigned(["worker-a", "worker-b"])).Order(StringComparer.Ordinal).Take(4)];
        fleet.Membership.SetWorkers("worker-a", "worker-b");
        await fleet.TickAsync(3);
        await fleet.WaitForAsync([.. Partitions.Except(released).Order(StringComparer.Ordinal)]);

        // Act
        fleet.Membership.SetWorkers("worker-a");
        await fleet.TickAsync(4);
        var held = await fleet.WaitForAsync(Assigned(["worker-a"]), reconcile: true);

        // Assert
        Assert.Equal(Assigned(["worker-a"]), held);
        Assert.Equal(released, fleet.Starts.Where(start => start.Value == 2).Select(start => start.Key)
            .Order(StringComparer.Ordinal));
    }

    /// <summary>A partition assigned back while it is still stopping starts again only after it has stopped.</summary>
    [Fact]
    public async Task ShouldRestartAfterStoppingGivenPartitionAssignedBack()
    {
        // Arrange
        await using var fleet = new Fleet(["worker-a"]);
        await fleet.TickAsync(2);
        await fleet.WaitForAsync(Assigned(["worker-a"]));
        var slow = Partitions.Except(Assigned(["worker-a", "worker-b"])).Order(StringComparer.Ordinal).First();
        fleet.Block(slow);
        fleet.Membership.SetWorkers("worker-a", "worker-b");
        await fleet.TickAsync(3);
        await fleet.Stopping(slow);

        // Act
        fleet.Membership.SetWorkers("worker-a");
        await fleet.TickAsync(4);
        var startsWhileStopping = fleet.Starts[slow];
        fleet.Unblock(slow);
        var held = await fleet.WaitForAsync(Assigned(["worker-a"]), reconcile: true);

        // Assert
        Assert.Equal(1, startsWhileStopping);
        Assert.Equal(Assigned(["worker-a"]), held);
        Assert.Equal(2, fleet.Starts[slow]);
        Assert.False(fleet.Overlapped);
    }

    /// <summary>A lease held by its previous owner is an expected handoff, so the new owner keeps asking promptly.</summary>
    [Fact]
    public async Task ShouldRetryPromptlyGivenLeaseStaysHeld()
    {
        // Arrange
        var clock = new ManualTestClock();
        var runner = new FleetPartitionRunner(new HeldLease(), new SingleWorkerMembership(), timeProvider: clock);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ReconciliationInterval = TimeSpan.FromMinutes(5)
        };
        using var lifetime = new CancellationTokenSource();
        var delays = new List<TimeSpan>();

        // Act
        var run = runner.RunAsync([Partitions[0]], (_, _) => Task.CompletedTask, options, lifetime.Token);

        while (delays.Count < 6)
        {
            var delay = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);

            if (delay == options.ReconciliationInterval)
                continue;

            delays.Add(delay);
            clock.Advance(delay);
        }

        await lifetime.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.All(delays, delay => Assert.InRange(delay, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)));
    }

    static string[] Assigned(string[] workers) =>
        [.. new FleetAssignmentCache().GetAssignments(Partitions, workers, "worker-a").Order(StringComparer.Ordinal)];

    sealed class HeldLease : IPartitionLeaseCompetitor
    {
        public Task WithLeaseAsync(
            string route,
            ulong ttlSecs,
            Func<CancellationToken, ValueTask> callback,
            LeaseExecutionOptions? options = null,
            CancellationToken ct = default
        ) => throw new LeaseException("Held", "HeldByOther", null, FitzErrorCodes.LeaseHeld);
    }

    /// <summary>Runs worker-a on a manual clock against an inventory the test controls.</summary>
    sealed class Fleet : IAsyncDisposable
    {
        readonly ConcurrentDictionary<string, byte> _active = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<string, TaskCompletionSource> _blocked = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<string, TaskCompletionSource> _stopping = new(StringComparer.Ordinal);
        readonly ManualTestClock _clock = new();
        readonly CancellationTokenSource _lifetime = new();
        readonly Task _run;

        internal Fleet(string[] workers, int releases = 16)
        {
            Membership = new MutableMembership(Selector, workers);
            _run = new FleetPartitionRunner(new InMemoryLeaseClient(), Membership, timeProvider: _clock)
                .RunAsync(Partitions, HoldAsync, new FleetRunOptions
                {
                    MembershipSelector = Selector,
                    WorkerId = "worker-a",
                    ReconciliationInterval = Interval,
                    MaxVoluntaryReleasesPerReconciliation = releases
                }, _lifetime.Token);
        }

        internal MutableMembership Membership { get; }
        internal ConcurrentDictionary<string, int> Starts { get; } = new(StringComparer.Ordinal);
        internal bool Overlapped { get; private set; }

        internal void Block(string partition) =>
            _blocked[partition] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Unblock(string partition)
        {
            if (_blocked.TryRemove(partition, out var blocked))
                blocked.SetResult();
        }

        internal Task Stopping(string partition) => Signal(partition).Task
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        internal async Task TickAsync(int count = 1)
        {
            for (var tick = 0; tick < count; tick++)
            {
                while (await _clock.WaitForDelayAsync(TestContext.Current.CancellationToken) != Interval)
                    continue;

                _clock.Advance(Interval);
            }
        }

        /// <summary>Returns the partitions held once they match, or whatever is held when time runs out.</summary>
        internal async Task<string[]> WaitForAsync(string[] expected, bool reconcile = false)
        {
            for (var attempt = 0; attempt < 200 && !Held().SequenceEqual(expected, StringComparer.Ordinal); attempt++)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);

                // A partition that has not finished stopping starts again on a later reconciliation.
                if (reconcile)
                    await TickAsync();
            }

            return Held();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var partition in _blocked.Keys)
                Unblock(partition);

            await _lifetime.CancelAsync();
            await _run.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            _lifetime.Dispose();
            await Membership.DisposeAsync();
        }

        string[] Held() => [.. _active.Keys.Order(StringComparer.Ordinal)];

        TaskCompletionSource Signal(string partition) => _stopping.GetOrAdd(partition,
            static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        async Task HoldAsync(string partition, CancellationToken ct)
        {
            Overlapped |= !_active.TryAdd(partition, 0);
            _ = Starts.AddOrUpdate(partition, 1, static (_, count) => count + 1);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Signal(partition).TrySetResult();

                if (_blocked.TryGetValue(partition, out var blocked))
                    await blocked.Task;
            }
            finally
            {
                _ = _active.TryRemove(partition, out _);
            }
        }
    }
}
