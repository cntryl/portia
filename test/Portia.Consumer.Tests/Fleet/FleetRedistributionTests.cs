using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class FleetRedistributionTests
{
    static readonly string[] Partitions = [.. Enumerable.Range(0, 8).Select(i => $"lease://fleet/parts/{i}")];

    static FleetRunOptions Options => new()
    {
        MembershipSelector = "lease://fleet/members/*",
        WorkerId = "a",
        ReconciliationInterval = TimeSpan.FromMilliseconds(10),
        MembershipSettleIntervals = 0,
        TakeoverGraceIntervals = 0
    };

    [Fact]
    public async Task ShouldMoveOnlyNewOwnersGivenJoinWhenWorkerLaterDeparts()
    {
        // Arrange
        var membership = new Membership();
        membership.Observer.Set("a");
        var state = new State();
        var clock = new ManualClock();
        var options = Options;
        var services = new ServiceCollection();
        _ = services.AddSingleton(state);
        _ = services.AddScoped<Workload>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        { ValidateScopes = true, ValidateOnBuild = true });
        using var cancellation = new CancellationTokenSource();

        // Act
        var run = new FleetPartitionRunner(new InMemoryLeaseClient(), membership, timeProvider: clock).RunAsync(
            Partitions, async (partition, ct) =>
            {
                await using var scope = provider.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<Workload>().RunAsync(partition, ct);
            }, options, cancellation.Token);

        // Assert
        try
        {
            await Until(() => state.Active.Count == 8);
            await clock.WaitForDelayAsync(options.ReconciliationInterval, TestContext.Current.CancellationToken);
            var original = state.Active.ToDictionary();
            membership.Observer.Set("b", "a");
            await AdvanceReconciliation(clock, options.ReconciliationInterval);
            await Until(() => state.Active.Count == 4);
            Assert.Equal([Partitions[2], Partitions[3], Partitions[5], Partitions[7]],
                state.Active.Keys.Order(StringComparer.Ordinal));

            foreach (var (route, scope) in state.Active)
                Assert.Equal(original[route], scope);

            // A released partition leaves the active set just before its scope is disposed.
            await Until(() => state.Disposed.Count == 4);
            membership.Observer.Set("a", "b", "c");
            await AdvanceReconciliation(clock, options.ReconciliationInterval);
            await Until(() => !state.Active.ContainsKey(Partitions[5]));
            membership.Observer.Set("c", "b", "a");
            await AdvanceReconciliation(clock, options.ReconciliationInterval);
            Assert.Equal(8, state.Starts);
            membership.Observer.Set("a");

            // A partition that is still releasing its lease starts again on a later reconciliation.
            await Until(() =>
            {
                clock.Advance(options.ReconciliationInterval);
                return state.Active.Count == 8;
            });
            Assert.Equal(13, state.Starts);
        }
        finally
        {
            cancellation.Cancel();
            await run;
        }

        Assert.Empty(state.Active);
        Assert.Equal(state.Starts, state.Disposed.Count);
    }

    static async Task AdvanceReconciliation(ManualClock clock, TimeSpan interval)
    {
        clock.Advance(interval);
        await clock.WaitForDelayAsync(interval);
    }

    [Fact]
    public async Task ShouldKeepWorkGivenUnavailableMembershipAndStopWhenSnapshotExcludesWorker()
    {
        // Arrange
        var membership = new Membership();
        membership.Observer.Set("a");
        var active = 0;
        using var cancellation = new CancellationTokenSource();
        var run = new FleetPartitionRunner(new InMemoryLeaseClient(), membership).RunAsync(Partitions,
            async (partition, ct) =>
            {
                _ = partition;
                _ = Interlocked.Increment(ref active);

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    _ = Interlocked.Decrement(ref active);
                }
            }, Options, cancellation.Token);
        var observed = new List<int>();

        // Act
        try
        {
            await Until(() => active == 8);
            observed.Add(active);
            // An unavailable inventory says nothing about ownership; held leases keep work exclusive.
            membership.Observer.IsReady = false;
            await Task.Delay(Options.ReconciliationInterval * 5, TestContext.Current.CancellationToken);
            observed.Add(active);
            membership.Observer.IsReady = true;
            await Until(() => active == 8);
            observed.Add(active);
            membership.Observer.Set("b");
            await Until(() => active == 0);
            observed.Add(active);
            membership.Observer.Set("a");
            await Until(() => active == 8);
            observed.Add(active);
        }
        finally
        {
            cancellation.Cancel();
            await run;
        }

        // Assert
        Assert.Equal([8, 8, 8, 0, 8], observed);
    }

    [Theory]
    [InlineData("lease://fleet/parts/*", null, 30)]
    [InlineData("lease://fleet/*/*", null, 30)]
    [InlineData("lease://fleet/members/a", null, 30)]
    [InlineData("lease://fleet/members/*", "", 30)]
    [InlineData("lease://fleet/members/*", "bad/id", 30)]
    [InlineData("lease://fleet/members/*", null, 0)]
    public async Task ShouldRejectConfigurationGivenInvalidFleetOptions(string selector, string? workerId, int ttl)
    {
        // Arrange
        var runner = new FleetPartitionRunner(new InMemoryLeaseClient(), new Membership());

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(Partitions,
            static (_, _) => Task.CompletedTask,
            Options with { MembershipSelector = selector, WorkerId = workerId, LeaseTtl = TimeSpan.FromSeconds(ttl) }, TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsAssignableFrom<ArgumentException>(error);
    }

    [Theory]
    [InlineData(30_000, 30UL)]
    [InlineData(1100, 2UL)]
    [InlineData(1, 1UL)]
    public async Task ShouldRetainGeneratedWorkerIdentityGivenMembershipFailureWhenBackingOff(
        int milliseconds,
        ulong expectedTtl
    )
    {
        // Arrange
        var clock = new ManualClock();
        var membership = new Membership { FailFirst = true, AutoSelf = true };
        var leases = new CapturingLeases();
        using var cancellation = new CancellationTokenSource();

        // Act
        var run = new FleetPartitionRunner(leases, membership, timeProvider: clock).RunAsync([Partitions[0]],
            (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct),
            Options with { WorkerId = null, LeaseTtl = TimeSpan.FromMilliseconds(milliseconds) }, cancellation.Token);

        // Assert
        try
        {
            // The retry delay is chosen by the runner's backoff policy, so the test observes it
            // instead of restating it: what matters is that the retry waits for it and no longer.
            var retry = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            Assert.InRange(retry, TimeSpan.Zero, FleetPartitionRunner.MaximumRetryBackoff);
            _ = Assert.Single(membership.Attempts);
            clock.Advance(retry - TimeSpan.FromTicks(1));
            _ = Assert.Single(membership.Attempts);
            clock.Advance(TimeSpan.FromTicks(1));
            await Until(() => leases.Ttl != 0 && leases.Options is not null);
            Assert.Equal(expectedTtl, leases.Ttl);
            Assert.False(leases.Options!.WaitForAvailability);
            Assert.Equal(2, membership.Attempts.Count);
            var workerIds = membership.Attempts.Select(options => options.WorkerId).ToArray();
            Assert.Equal(workerIds[0], workerIds[1]);
            Assert.Equal(4, Guid.Parse(workerIds[0]!).Version);
        }
        finally
        {
            cancellation.Cancel();
            await run;
        }
    }

    [Fact]
    public async Task ShouldStopActiveWorkGivenInventoryFailureBeforeMembershipRetry()
    {
        // Arrange
        var clock = new ManualClock();
        var membership = new Membership { AutoSelf = true };
        var active = 0;
        using var cancellation = new CancellationTokenSource();

        // Act
        var run = new FleetPartitionRunner(new InMemoryLeaseClient(), membership, timeProvider: clock).RunAsync(
            Partitions,
            async (partition, ct) =>
            {
                _ = partition;
                _ = Interlocked.Increment(ref active);

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    _ = Interlocked.Decrement(ref active);
                }
            }, Options, cancellation.Token);

        // Assert
        try
        {
            _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            await Until(() => active == 8);
            membership.Observer.FailView = true;
            clock.Advance(Options.ReconciliationInterval);
            // The point of the test is the ordering — work stops, and only then is membership
            // retried — so it asserts on that state rather than on which timer fires first.
            await Until(() => active == 0);
            _ = Assert.Single(membership.Attempts);
            membership.Observer.FailView = false;
            await UntilAdvanced(clock, () => membership.Attempts.Count == 2);
            await Until(() => active == 8);
        }
        finally
        {
            cancellation.Cancel();
            await run;
        }

        Assert.Equal(0, active);
    }

    [Fact]
    public async Task ShouldRetryPromptlyGivenMembershipFailsAfterHealthySession()
    {
        // Arrange
        var clock = new ManualClock();
        var membership = new Membership { AutoSelf = true };
        membership.Observer.FailView = true;
        var options = Options with { PartitionStopTimeout = TimeSpan.FromSeconds(45) };
        using var cancellation = new CancellationTokenSource();
        var active = 0;
        var run = new FleetPartitionRunner(new InMemoryLeaseClient(), membership, timeProvider: clock).RunAsync(
            [Partitions[0]], async (partition, ct) =>
            {
                _ = Interlocked.Increment(ref active);

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    _ = Interlocked.Decrement(ref active);
                }
            }, options, cancellation.Token);
        TimeSpan retry;

        try
        {
            // Six failed sessions in a row grow the retry delay to its ceiling.
            for (var failure = 1; failure <= 6; failure++)
            {
                var delay = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
                membership.Observer.FailView = failure < 6;
                clock.Advance(delay);
            }

            // The seventh session is healthy: membership is visible and the partition runs.
            await Until(() => active == 1);

            // Act
            membership.Observer.FailView = true;
            do
            {
                retry = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
                clock.Advance(options.ReconciliationInterval);
            } while (retry == options.ReconciliationInterval || retry == options.PartitionStopTimeout);
        }
        finally
        {
            cancellation.Cancel();
            await run;
        }

        // Assert

        Assert.InRange(retry, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    // The retry delay belongs to the runner's backoff policy, so a test waiting on a retry drives
    // the clock past the policy's ceiling instead of restating whatever delay it happened to pick.
    internal static async Task UntilAdvanced(ManualClock clock, Func<bool> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        while (!predicate())
        {
            clock.Advance(FleetPartitionRunner.MaximumRetryBackoff);
            await Task.Delay(5, deadline.Token);
        }
    }

    internal static async Task Until(Func<bool> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        while (!predicate())
            await Task.Delay(5, deadline.Token);
    }

    sealed class CapturingLeases : IPartitionLeaseCompetitor
    {
        public ulong Ttl { get; private set; }
        public LeaseExecutionOptions? Options { get; private set; }

        public async Task WithLeaseAsync(
            string route,
            ulong ttlSecs,
            Func<CancellationToken, ValueTask> callback,
            LeaseExecutionOptions? options = null,
            CancellationToken ct = default
        )
        {
            Ttl = ttlSecs;
            Options = options;
            await callback(ct);
        }
    }

    public sealed class State
    {
        int _starts;
        public ConcurrentDictionary<string, Guid> Active { get; } = new();
        public ConcurrentBag<Guid> Disposed { get; } = [];
        public int Starts => Volatile.Read(ref _starts);
        public void Started() => Interlocked.Increment(ref _starts);
    }

    public sealed class Workload(State state) : IPartitionWorkload, IDisposable
    {
        readonly Guid _id = Guid.NewGuid();
        public void Dispose() => state.Disposed.Add(_id);

        public async Task RunAsync(string partition, CancellationToken ct)
        {
            state.Started();
            Assert.True(state.Active.TryAdd(partition, _id));

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                _ = state.Active.TryRemove(partition, out _);
            }
        }
    }

    sealed class Membership : IFleetMembership
    {
        public Observer Observer { get; } = new();
        public bool FailFirst { get; init; }
        public bool AutoSelf { get; init; }
        public ConcurrentQueue<FleetRunOptions> Attempts { get; } = new();

        public Task RunAsync(
            FleetRunOptions options,
            Func<ILeaseInventoryObserver, CancellationToken, Task> callback,
            CancellationToken ct = default
        )
        {
            Attempts.Enqueue(options);

            if (FailFirst && Attempts.Count == 1)
            {
                throw new IOException("Membership unavailable");
            }


            if (AutoSelf)
            {
                Observer.Set(options.WorkerId!);
            }

            return callback(Observer, ct);
        }
    }

    sealed class Observer : ILeaseInventoryObserver
    {
        volatile bool _ready = true;
        volatile IReadOnlyDictionary<string, LeaseListItem> _view = new Dictionary<string, LeaseListItem>();
        public bool FailView { get; set; }

        public bool IsReady
        {
            get => _ready;
            set => _ready = value;
        }

        public IReadOnlyDictionary<string, LeaseListItem> View =>
            FailView ? throw new IOException("Inventory failed") : new Dictionary<string, LeaseListItem>(_view);

        public IAsyncEnumerable<LeaseInventoryUpdate> Updates => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Set(params string[] workers) => _view = workers.ToDictionary(
            worker => "lease://fleet/members/" + worker,
            worker => new LeaseListItem("lease://fleet/members/" + worker, "owner", 1, DateTimeOffset.UnixEpoch,
                TimeSpan.FromSeconds(30), 0));
    }
}
