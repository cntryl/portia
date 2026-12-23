using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Cntryl.Portia.Consumer;

[Trait("Category", "BrokerIntegration")]
public sealed class FleetBrokerTests
{
    [Fact]
    public async Task ShouldPublishActivePartitionGivenStartCountRecorded()
    {
        // Arrange
        const string route = "lease://test/parts/one";
        using var comparer = new PausedStartCountComparer();
        var active = new ConcurrentDictionary<string, bool>();
        var starts = new ConcurrentDictionary<string, int>(comparer);
        using var lifetime = new CancellationTokenSource();
        var publishedBeforeStartRecorded = false;
        Task? hold = null;
        Exception? stopped = null;

        // Act
        try
        {
            hold = Task.Run(() => Hold(route, active, starts, lifetime.Token), TestContext.Current.CancellationToken);
            await comparer.RecordingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            publishedBeforeStartRecorded = active.ContainsKey(route);
        }
        finally
        {
            comparer.Resume();
            await lifetime.CancelAsync();

            if (hold is not null)
                stopped = await Record.ExceptionAsync(() => hold.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }

        // Assert
        Assert.False(publishedBeforeStartRecorded,
            "An active partition must not be visible before its start count, or takeover assertions can read the previous count.");
        Assert.Equal(1, starts[route]);
        Assert.Empty(active);
        Assert.IsAssignableFrom<OperationCanceledException>(stopped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRestoreAllPartitionsGivenScaleOutWhenWorkerDepartsOrCrashes(bool crash)
    {
        // Arrange
        await using var first = await ConsumerBroker.ConnectAsync();
        var second = await ConsumerBroker.ConnectAsync();
        var realm = "fleet-" + Guid.NewGuid().ToString("N");
        var partitions = Enumerable.Range(0, 8).Select(i => $"lease://{realm}/parts/{i}").ToArray();
        var workerB = Enumerable.Range(0, 100).Select(i => "b" + i).First(worker =>
        {
            var count = partitions.Count(route => Owner(route, "a", worker) == worker);
            return count > 0 && count < partitions.Length;
        });
        var options = new FleetRunOptions
        {
            MembershipSelector = $"lease://{realm}/members/*",
            WorkerId = "a",
            // Long enough that a CPU stall cannot expire a healthy worker's membership or partition lease.
            // An expired lease is correctly restarted, which this test would misread as B's arrival
            // restarting a retained assignment.
            LeaseTtl = TimeSpan.FromSeconds(10),
            ReconciliationInterval = TimeSpan.FromMilliseconds(100)
        };
        var activeA = new ConcurrentDictionary<string, bool>();
        var activeB = new ConcurrentDictionary<string, bool>();
        var startsA = new ConcurrentDictionary<string, int>();
        using var cancelA = new CancellationTokenSource();
        using var cancelB = new CancellationTokenSource();
        var runnerA = new FleetPartitionRunner(new FitzPartitionLeaseCompetitor(first.Lease),
            new FitzFleetMembership(first.Lease));
        var runnerB = new FleetPartitionRunner(new FitzPartitionLeaseCompetitor(second.Lease),
            new FitzFleetMembership(second.Lease));
        var runA = runnerA.RunAsync(partitions, (route, ct) => Hold(route, activeA, startsA, ct), options,
            cancelA.Token);

        // Act
        Task? runB = null;

        // Assert
        try
        {
            await Until(() => activeA.Count == partitions.Length);
            var original = activeA.ToDictionary();
            runB = runnerB.RunAsync([.. partitions.Reverse()], (route, ct) => Hold(route, activeB, null, ct),
                options with { WorkerId = workerB }, cancelB.Token);
            var expectedB = partitions.Where(route => Owner(route, "a", workerB) == workerB)
                .ToHashSet(StringComparer.Ordinal);

            try
            {
                await Until(() =>
                    expectedB.SetEquals(activeB.Keys) && activeA.Count + activeB.Count == partitions.Length);
            }
            catch (OperationCanceledException error)
            {
                throw new InvalidOperationException(
                    $"Fleet did not converge. Expected B: [{string.Join(",", expectedB)}]; "
                    + $"active A: [{string.Join(",", activeA.Keys)}]; active B: [{string.Join(",", activeB.Keys)}].",
                    error);
            }


            foreach (var route in activeA.Keys)
            {
                Assert.Equal(original[route], activeA[route]);
                Assert.Equal(1, startsA[route]);
            }

            Assert.Empty(activeA.Keys.Intersect(activeB.Keys));

            if (crash)
            {
                await second.DisposeAsync();
            }
            else
            {
                cancelB.Cancel();
            }


            await Until(() => activeA.Count == partitions.Length);
            Assert.All(expectedB, route => Assert.Equal(2, startsA[route]));
            Assert.All(partitions.Except(expectedB), route => Assert.Equal(1, startsA[route]));
        }
        finally
        {
            cancelA.Cancel();
            cancelB.Cancel();
            await runA.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            if (runB is not null)
            {
                await runB.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }


            await second.DisposeAsync();
        }

        Assert.Empty(activeA);
        Assert.Empty(activeB);
    }

    [Fact]
    public async Task ShouldTakeOverReleasedPartitionsGivenWorkerStopsWithSlowPartition()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var first = await ConsumerBroker.ConnectAsync();
        await using var second = await ConsumerBroker.ConnectAsync();
        var realm = "slow-stop-" + Guid.NewGuid().ToString("N");
        var partitions = Enumerable.Range(0, 16).Select(i => $"lease://{realm}/parts/{i}").ToArray();
        var expectedB = partitions.Where(route => Owner(route, "a", "b") == "b").ToArray();
        var slow = expectedB[0];
        var options = new FleetRunOptions
        {
            MembershipSelector = $"lease://{realm}/members/*",
            WorkerId = "a",
            ReconciliationInterval = TimeSpan.FromMilliseconds(100)
        };
        var activeA = new ConcurrentDictionary<string, bool>();
        var activeB = new ConcurrentDictionary<string, bool>();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelA = new CancellationTokenSource();
        using var cancelB = new CancellationTokenSource();
        var runA = new FleetPartitionRunner(new FitzPartitionLeaseCompetitor(first.Lease), new FitzFleetMembership(first.Lease))
            .RunAsync(partitions, (route, token) => Hold(route, activeA, null, token), options, cancelA.Token);
        var runB = new FleetPartitionRunner(new FitzPartitionLeaseCompetitor(second.Lease), new FitzFleetMembership(second.Lease))
            .RunAsync(partitions, async (route, token) =>
            {
                _ = await Record.ExceptionAsync(() => Hold(route, activeB, null, token));

                if (route == slow)
                    await finish.Task;
            }, options with { WorkerId = "b" }, cancelB.Token);
        Exception? takeover;
        bool stillStopping, overlapped;

        // Act
        try
        {
            await Until(() => expectedB.ToHashSet().SetEquals(activeB.Keys) && activeA.Count + activeB.Count == partitions.Length);
            await cancelB.CancelAsync();
            takeover = await Record.ExceptionAsync(() => Until(() => activeA.Count == partitions.Length - 1));
            stillStopping = !runB.IsCompleted;
            overlapped = activeA.ContainsKey(slow);
            finish.SetResult();
            await runB.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await Until(() => activeA.Count == partitions.Length);
        }
        finally
        {
            _ = finish.TrySetResult();
            await cancelB.CancelAsync();
            await cancelA.CancelAsync();
            await Task.WhenAll(runA, runB).WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        // Assert
        Assert.Null(takeover);
        Assert.True(stillStopping);
        Assert.False(overlapped);
    }

    [Fact]
    public async Task ShouldExpireMembershipAndPartitionBeforeTakeoverGivenUnrenewedLeases()
    {
        // Arrange
        await using var stalled = await ConsumerBroker.ConnectAsync();
        await using var survivor = await ConsumerBroker.ConnectAsync();
        var realm = "expiry-" + Guid.NewGuid().ToString("N");
        var partition = $"lease://{realm}/parts/one";
        var rankedWorkers = Enumerable.Range(0, 100)
            .Select(i => "ghost" + i)
            .Select(worker => (Worker: worker, Score: Score(partition, worker)))
            .OrderByDescending(candidate => candidate.Score, StringComparer.Ordinal)
            .ToArray();
        var ghost = rankedWorkers[0].Worker;

        // Act
        var survivorWorkerId = rankedWorkers.First(candidate =>
            StringComparer.Ordinal.Compare(candidate.Score, rankedWorkers[0].Score) < 0).Worker;

        // Assert
        Assert.Equal(ghost, Owner(partition, survivorWorkerId, ghost));
        // Unmanaged leases intentionally receive no renewals. Keep the connection alive to
        // distinguish TTL expiry from a broker's session-disconnect cleanup.
        await using var member = await stalled.Lease.AcquireAsync($"lease://{realm}/members/{ghost}",
            TimeSpan.FromSeconds(2), ct: TestContext.Current.CancellationToken);
        await using var lease = await stalled.Lease.AcquireAsync(partition, TimeSpan.FromSeconds(2), ct: TestContext.Current.CancellationToken);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var runner = new FleetPartitionRunner(new FitzPartitionLeaseCompetitor(survivor.Lease),
            new FitzFleetMembership(survivor.Lease));
        var run = runner.RunAsync([partition], (route, ct) =>
        {
            _ = acquired.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, new FleetRunOptions
        {
            MembershipSelector = $"lease://{realm}/members/*",
            WorkerId = survivorWorkerId,
            LeaseTtl = TimeSpan.FromSeconds(2),
            ReconciliationInterval = TimeSpan.FromMilliseconds(100)
        }, cancellation.Token);

        try
        {
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(acquired.Task.IsCompleted);
            await acquired.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        }
        finally
        {
            cancellation.Cancel();
            await run;
        }
    }

    static async Task Hold(
        string route,
        ConcurrentDictionary<string, bool> active,
        ConcurrentDictionary<string, int>? starts,
        CancellationToken ct
    )
    {
        _ = starts?.AddOrUpdate(route, 1, (_, count) => count + 1);
        // Active is the test's publication point: a reader observing it must also see the
        // completed start count, including the second start after ownership returns.
        Assert.True(active.TryAdd(route, true));

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        finally
        {
            _ = active.TryRemove(route, out _);
        }
    }

    static async Task Until(Func<bool> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        while (!predicate())
            await Task.Delay(20, deadline.Token);
    }

    sealed class PausedStartCountComparer : IEqualityComparer<string>, IDisposable
    {
        readonly ManualResetEventSlim _resume = new();

        internal TaskCompletionSource RecordingStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Equals(string? x, string? y) => StringComparer.Ordinal.Equals(x, y);

        public int GetHashCode(string obj)
        {
            RecordingStarted.TrySetResult();

            if (!_resume.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The start-count recording was not released.");

            return StringComparer.Ordinal.GetHashCode(obj);
        }

        internal void Resume() => _resume.Set();
        public void Dispose() => _resume.Dispose();
    }

    static string Owner(string route, params string[] workers) =>
        workers.MaxBy(worker => Score(route, worker), StringComparer.Ordinal)!;

    static string Score(string route, string worker)
    {
        using var bytes = new MemoryStream();

        foreach (var value in new[] { route, worker })
        {
            var utf8 = Encoding.UTF8.GetBytes(value);
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, utf8.Length);
            bytes.Write(length);
            bytes.Write(utf8);
        }


        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
    }
}
