using System.Collections;
using System.Collections.Concurrent;

namespace Cntryl.Portia;

/// <summary>Workloads are owned through a fixed set of tenant-affine shard leases, not one lease per workload.</summary>
public sealed class ShardedWorkloadCoordinatorTests
{
    /// <summary>A shard driver gets immutable membership snapshots for the life of its lease.</summary>
    [Fact]
    public async Task ShouldRefreshMembershipGivenAnOwnedShard()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = lifetime.Token;
        var leases = new InMemoryLeaseClient();
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with { ShardCount = 1 };
        var coordinator = new ShardedWorkloadCoordinator(leases, new SingleWorkerMembership(), options);
        var first = new WorkloadIdentity("bootstrap");
        var second = new WorkloadIdentity("projector", new TenantId("a"));
        IReadOnlyCollection<WorkloadIdentity> membership = [first];
        var ready = new TaskCompletionSource<Func<ShardedWorkloadCoordinator.ShardWorkloads>>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var run = coordinator.RunShardsAsync(() => Volatile.Read(ref membership), async (snapshot, token) =>
        {
            ready.SetResult(snapshot);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, ct);
        ShardedWorkloadCoordinator.ShardWorkloads before;
        ShardedWorkloadCoordinator.ShardWorkloads after;

        try
        {
            var snapshot = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            before = snapshot();
            Volatile.Write(ref membership, [first, second]);
            after = snapshot();
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(first, Assert.Single(before));
        Assert.Equal(2, after.Count);
        Assert.Contains(first, after);
        Assert.Contains(second, after);
        Assert.Single(leases.Acquisitions);
    }

    /// <summary>Retains tenant membership independently of processor count.</summary>
    [Fact]
    public void ShouldIndexOwnedTenantsWithoutMaterializingWorkloadsGivenCompactFleetSnapshot()
    {
        // Arrange
        const int tenantCount = 1_000;
        const int processorCount = 473;
        const int shardCount = 64;
        var tenants = Enumerable.Range(0, tenantCount).Select(index => new TenantId($"tenant-{index}")).ToArray();
        var shard = FitzWorkloadShards.Shard(tenants[0], shardCount);
        var expected = tenants.Where(tenant => FitzWorkloadShards.Shard(tenant, shardCount) == shard).ToHashSet();
        var small = CreateBuckets(1);
        var large = CreateBuckets(processorCount);
        // Warm the lookup before measuring the same index with different processor counts.
        _ = CreateBuckets(1).Get(shard);

        // Act
        var (few, smallAllocation) = Measure(small);
        var (selected, largeAllocation) = Measure(large);
        var expanded = selected.ToArray();

        // Assert
        Assert.Equal(expected.Count, few.Count);
        Assert.Equal(expected.Count * processorCount, selected.Count);
        Assert.Equal(selected.Count, expanded.Distinct().Count());
        Assert.All(expanded, identity => Assert.Contains(identity.Tenant!.Value, expected));
        Assert.True(largeAllocation <= smallAllocation + 64 * 1024,
            $"A shard allocated {largeAllocation:N0} bytes with {processorCount} processors and {smallAllocation:N0} with one.");

        ShardedWorkloadCoordinator.ShardBuckets CreateBuckets(int processors)
        {
            var registrations = Enumerable.Range(0, processors)
                .Select(index => new CoordinatedWorkload($"processor-{index}", WorkloadScope.PerTenant,
                    static (_, _) => Task.CompletedTask)).ToArray();
            var registry = new ActiveWorkloadRegistry(registrations);

            foreach (var tenant in tenants)
                registry.TenantStarted(tenant);

            var snapshot = registry.Snapshot();
            return new ShardedWorkloadCoordinator.ShardBuckets(() => snapshot, shardCount);
        }

        (IReadOnlyCollection<WorkloadIdentity> Identities, long Bytes) Measure(ShardedWorkloadCoordinator.ShardBuckets buckets)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var identities = buckets.Get(shard);
            return (identities, GC.GetAllocatedBytesForCurrentThread() - before);
        }
    }

    /// <summary>Removes revoked tenant work, given a compact snapshot update.</summary>
    [Fact]
    public void ShouldRemoveRevokedTenantGivenCompactSnapshotUpdate()
    {
        // Arrange
        const int shardCount = 16;
        var registrations = new[]
        {
            new CoordinatedWorkload("processor", WorkloadScope.PerTenant, static (_, _) => Task.CompletedTask)
        };
        var registry = new ActiveWorkloadRegistry(registrations);
        var revoked = new TenantId("revoked");
        var retained = Enumerable.Range(0, 1_000).Select(index => new TenantId($"retained-{index}"))
            .First(tenant => FitzWorkloadShards.Shard(tenant, shardCount) ==
                             FitzWorkloadShards.Shard(revoked, shardCount));
        registry.TenantStarted(revoked);
        registry.TenantStarted(retained);
        var snapshot = registry.Snapshot();
        var buckets = new ShardedWorkloadCoordinator.ShardBuckets(() => snapshot, shardCount);
        var shard = FitzWorkloadShards.Shard(revoked, shardCount);
        var beforeRemoval = buckets.Get(shard);

        // Act
        registry.TenantStopped(revoked);
        snapshot = registry.Snapshot();
        var afterRemoval = buckets.Get(shard);

        // Assert
        Assert.Contains(new WorkloadIdentity("processor", revoked), beforeRemoval);
        Assert.DoesNotContain(new WorkloadIdentity("processor", revoked), afterRemoval);
        Assert.Contains(new WorkloadIdentity("processor", retained), afterRemoval);
        Assert.NotSame(beforeRemoval, afterRemoval);
    }

    /// <summary>Waiting for initial pass capacity must not materialize a whole shard of callbacks.</summary>
    [Fact]
    public async Task ShouldDeferStartsUntilAdmissionDrainsGivenSaturatedWorker()
    {
        // Arrange
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ShardCount = 1,
            ReconciliationInterval = TimeSpan.FromMilliseconds(20)
        };
        var admission = new WorkerAdmission(1, TimeProvider.System);
        var coordinator = new ShardedWorkloadCoordinator(new InMemoryLeaseClient(), new SingleWorkerMembership(), options,
            startConcurrency: 1, admission: admission);
        var workloads = Identities(tenants: 4, processors: 256);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var held = await admission.EnterAsync([], false, lifetime.Token);
        var completed = 0;
        var peak = 0;

        // Act
        var run = coordinator.RunAsync(() => workloads, async (_, token) =>
        {
            var entering = admission.EnterAsync([], false, token);
            peak = Math.Max(peak, admission.ObserveWorker().Queued);
            using (await entering)
                Interlocked.Increment(ref completed);

            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, lifetime.Token);

        try
        {
            await WaitUntilAsync(() => admission.ObserveWorker().Queued >= 256);
            await Task.Delay(TimeSpan.FromMilliseconds(200), lifetime.Token);
            held.Dispose();
            await WaitUntilAsync(() => Volatile.Read(ref completed) == workloads.Length);
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.InRange(peak, 1, 256);
        Assert.Equal(workloads.Length, completed);
        Assert.Equal(0, admission.ObserveWorker().Queued);
    }

    /// <summary>Starting one workload holds startup admission until its callback has yielded.</summary>
    [Fact]
    public async Task ShouldBoundSynchronousStartupGivenWorkloadsOnDifferentShards()
    {
        // Arrange
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with { ShardCount = 2 };
        var coordinator = new ShardedWorkloadCoordinator(new InMemoryLeaseClient(), new SingleWorkerMembership(), options,
            startConcurrency: 1);
        var workloads = Identities(tenants: 20, processors: 1)
            .GroupBy(identity => FitzWorkloadShards.Shard(identity, options.ShardCount))
            .Select(group => group.First()).ToArray();
        using var lifetime = new CancellationTokenSource();
        using var allowFirstToYield = new ManualResetEventSlim();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var ct = TestContext.Current.CancellationToken;

        // Act
        var run = coordinator.RunAsync(() => workloads, (identity, token) =>
        {
            if (Interlocked.Increment(ref started) == 1)
            {
                _ = firstStarted.TrySetResult();
                allowFirstToYield.Wait(token);
            }
            else
            {
                _ = secondStarted.TrySetResult();
            }

            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, lifetime.Token);
        bool enteredWhileBlocked;

        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            enteredWhileBlocked = await Task.WhenAny(secondStarted.Task, Task.Delay(TimeSpan.FromSeconds(1), ct)) ==
                                  secondStarted.Task;
            allowFirstToYield.Set();
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            allowFirstToYield.Set();
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.False(enteredWhileBlocked);
        Assert.Equal(2, Volatile.Read(ref started));
    }

    /// <summary>Every workload of a tenant lands on one shard, and placement is stable.</summary>
    [Fact]
    public void ShouldPlaceTenantWorkloadsOnOneShardGivenSameTenant()
    {
        // Arrange
        var tenant = new TenantId("tenant-7");

        // Act
        var shards = Enumerable.Range(0, 50).Select(index =>
            FitzWorkloadShards.Shard(new WorkloadIdentity($"processor-{index}", tenant), 256)).ToHashSet();

        // Assert
        Assert.Single(shards);
        Assert.Equal(shards.Single(), FitzWorkloadShards.Shard(new WorkloadIdentity("other", tenant), 256));
    }

    /// <summary>Tenants spread over the shards instead of piling onto a few.</summary>
    [Fact]
    public void ShouldSpreadTenantsGivenManyTenants()
    {
        // Arrange
        var tenants = Enumerable.Range(0, 10_000).Select(index => new TenantId($"t{index}"));

        // Act
        var counts = tenants.GroupBy(tenant => FitzWorkloadShards.Shard(new WorkloadIdentity("p", tenant), 256))
            .Select(group => group.Count()).ToArray();

        // Assert
        Assert.Equal(256, counts.Length);
        Assert.InRange(counts.Max() / (10_000 / 256.0), 1, 1.5);
    }

    /// <summary>A worker retains buckets only for shards it supervises, even with a large fleet.</summary>
    [Fact]
    public void ShouldRetainOnlyRequestedShardGivenLargeFleetMembership()
    {
        // Arrange
        const int shardCount = 256;
        var workloads = Identities(tenants: 1_000, processors: 8);
        var buckets = new ShardedWorkloadCoordinator.ShardBuckets(() => workloads, shardCount);
        var shard = FitzWorkloadShards.Shard(workloads[0], shardCount);

        // Act
        var selected = buckets.Get(shard);

        // Assert
        Assert.NotEmpty(selected);
        Assert.True(selected.Count < workloads.Length);
        Assert.Equal(1, buckets.CachedShardCount);
    }

    /// <summary>A shard bucket is released when its supervisor stops.</summary>
    [Fact]
    public void ShouldReleaseShardBucketGivenSupervisorStops()
    {
        // Arrange
        const int shardCount = 256;
        var workloads = Identities(tenants: 1_000, processors: 8);
        var buckets = new ShardedWorkloadCoordinator.ShardBuckets(() => workloads, shardCount);
        var shard = FitzWorkloadShards.Shard(workloads[0], shardCount);
        _ = buckets.Get(shard);

        // Act
        buckets.Release(shard);

        // Assert
        Assert.Equal(0, buckets.CachedShardCount);
    }

    /// <summary>Active shards share one membership scan after a new snapshot is published.</summary>
    [Fact]
    public void ShouldScanMembershipOnceGivenSeveralActiveShardsAndNewSnapshot()
    {
        // Arrange
        const int shardCount = 8;
        var initial = Identities(tenants: 100, processors: 8);
        var updated = new CountingSnapshot(initial[8..]);
        IReadOnlyCollection<WorkloadIdentity> snapshot = initial;
        var buckets = new ShardedWorkloadCoordinator.ShardBuckets(() => snapshot, shardCount);

        for (var shard = 0; shard < shardCount; shard++)
            _ = buckets.Get(shard);

        snapshot = updated;

        // Act
        var observed = Enumerable.Range(0, shardCount).SelectMany(buckets.Get).ToHashSet();

        // Assert
        Assert.Equal(1, updated.Enumerations);
        Assert.True(observed.SetEquals(initial[8..]));
    }

    sealed class CountingSnapshot(WorkloadIdentity[] items) : IReadOnlyCollection<WorkloadIdentity>
    {
        public int Count => items.Length;
        public int Enumerations { get; private set; }

        public IEnumerator<WorkloadIdentity> GetEnumerator()
        {
            Enumerations++;
            return ((IEnumerable<WorkloadIdentity>)items).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Many workloads are run under no more leases than there are shards.</summary>
    [Fact]
    public async Task ShouldRunEveryWorkloadUnderShardLeasesGivenMoreWorkloadsThanShards()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ShardCount = 8,
            ReconciliationInterval = TimeSpan.FromMilliseconds(20)
        };
        var coordinator = new ShardedWorkloadCoordinator(leases, new SingleWorkerMembership(), options);
        var workloads = Identities(tenants: 20, processors: 10);
        var started = new ConcurrentDictionary<WorkloadIdentity, byte>();
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => workloads, async (identity, token) =>
        {
            started[identity] = 0;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, lifetime.Token);

        // Act
        await WaitUntilAsync(() => started.Count == workloads.Length);
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(workloads.Length, started.Count);
        Assert.InRange(leases.Acquisitions.Distinct().Count(), 1, 8);
        Assert.All(leases.Acquisitions, route => Assert.Contains("-shards/", route, StringComparison.Ordinal));
    }

    /// <summary>A failing workload restarts on its own; its shard and the shard's other workloads keep running.</summary>
    [Fact]
    public async Task ShouldRestartOnlyTheFailedWorkloadGivenWorkloadFault()
    {
        // Arrange
        var leases = new InMemoryLeaseClient();
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ShardCount = 1,
            ReconciliationInterval = TimeSpan.FromMilliseconds(20)
        };
        var coordinator = new ShardedWorkloadCoordinator(leases, new SingleWorkerMembership(), options);
        var failing = new WorkloadIdentity("failing", new TenantId("a"));
        var steady = new WorkloadIdentity("steady", new TenantId("a"));
        WorkloadIdentity[] workloads = [failing, steady];
        var failingRuns = 0;
        var steadyRuns = 0;
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => workloads, async (identity, token) =>
        {
            if (identity == failing)
            {
                _ = Interlocked.Increment(ref failingRuns);
                throw new IOException("transient workload failure");
            }

            _ = Interlocked.Increment(ref steadyRuns);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, lifetime.Token);

        // Act
        await WaitUntilAsync(() => Volatile.Read(ref failingRuns) >= 2);
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(1, steadyRuns);
        Assert.Single(leases.Acquisitions);
    }

    /// <summary>A workload removed from the owned set is stopped; the rest keep running.</summary>
    [Fact]
    public async Task ShouldStopOnlyTheRemovedWorkloadGivenWorkloadRemoved()
    {
        // Arrange
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ShardCount = 1,
            ReconciliationInterval = TimeSpan.FromMilliseconds(20)
        };
        var coordinator = new ShardedWorkloadCoordinator(new InMemoryLeaseClient(), new SingleWorkerMembership(), options);
        var removed = new WorkloadIdentity("removed", new TenantId("a"));
        var kept = new WorkloadIdentity("kept", new TenantId("a"));
        IReadOnlyCollection<WorkloadIdentity> workloads = [removed, kept];
        var stopped = new ConcurrentDictionary<WorkloadIdentity, byte>();
        var started = new ConcurrentDictionary<WorkloadIdentity, byte>();
        var keptHeartbeats = 0;
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => Volatile.Read(ref workloads), async (identity, token) =>
        {
            started[identity] = 0;

            try
            {
                if (identity == kept)
                {
                    while (!token.IsCancellationRequested)
                    {
                        _ = Interlocked.Increment(ref keptHeartbeats);
                        await Task.Delay(20, token);
                    }
                }
                else
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
            }
            finally
            {
                stopped[identity] = 0;
            }
        }, lifetime.Token);
        await WaitUntilAsync(() => started.Count == 2);

        // Act
        Volatile.Write(ref workloads, [kept]);
        await WaitUntilAsync(() => stopped.ContainsKey(removed));
        var keptStopped = stopped.ContainsKey(kept);
        var heartbeatsBeforeRemoval = Volatile.Read(ref keptHeartbeats);
        await Task.Delay(60, lifetime.Token);
        var heartbeatsAfterRemoval = Volatile.Read(ref keptHeartbeats);
        var coordinatorFaulted = run.IsFaulted;
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // Assert
        Assert.False(keptStopped);
        Assert.True(heartbeatsAfterRemoval > heartbeatsBeforeRemoval);
        Assert.False(coordinatorFaulted);
    }

    /// <summary>A reappearing identity cannot overlap its previous callback while a sibling can start.</summary>
    [Fact]
    public async Task ShouldWaitForRevokedCallbackGivenIdentityReappearsDuringCleanup()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ShardCount = 1,
            ReconciliationInterval = TimeSpan.FromMilliseconds(20)
        };
        var coordinator = new ShardedWorkloadCoordinator(new InMemoryLeaseClient(), new SingleWorkerMembership(),
            options, startConcurrency: 1);
        var returning = new WorkloadIdentity("returning", new TenantId("a"));
        var sibling = new WorkloadIdentity("sibling", new TenantId("a"));
        IReadOnlyCollection<WorkloadIdentity> workloads = [returning];
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => Volatile.Read(ref workloads), async (identity, token) =>
        {
            if (identity == sibling)
            {
                _ = siblingStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return;
            }

            if (Interlocked.Increment(ref attempts) > 1)
            {
                _ = restarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return;
            }

            using var registration = token.Register(() => cancelled.TrySetResult());
            _ = firstStarted.TrySetResult();
            await finishCleanup.Task;
        }, lifetime.Token);
        int attemptsWhileCleaningUp;

        // Act
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Volatile.Write(ref workloads, []);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Volatile.Write(ref workloads, [returning, sibling]);
            await siblingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            attemptsWhileCleaningUp = Volatile.Read(ref attempts);
            _ = finishCleanup.TrySetResult();
            await restarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            _ = finishCleanup.TrySetResult();
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.Equal(1, attemptsWhileCleaningUp);
        Assert.Equal(2, Volatile.Read(ref attempts));
    }

    /// <summary>One blocking cancellation callback cannot delay cancellation of its removed siblings.</summary>
    [Fact]
    public async Task ShouldCancelEveryRemovedWorkloadGivenOneCancellationCallbackBlocks()
    {
        // Arrange
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ShardCount = 1,
            ReconciliationInterval = TimeSpan.FromMilliseconds(10)
        };
        var coordinator = new ShardedWorkloadCoordinator(new InMemoryLeaseClient(), new SingleWorkerMembership(), options);
        var first = new WorkloadIdentity("first", new TenantId("a"));
        var second = new WorkloadIdentity("second", new TenantId("a"));
        IReadOnlyCollection<WorkloadIdentity> workloads = [first, second];
        var cancellationCallbacks = 0;
        var started = 0;
        var releaseCancellation = new ManualResetEventSlim();
        var registrations = new List<CancellationTokenRegistration>();
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => Volatile.Read(ref workloads), async (identity, token) =>
        {
            _ = identity;
            registrations.Add(token.Register(() =>
            {
                _ = Interlocked.Increment(ref cancellationCallbacks);
                releaseCancellation.Wait(CancellationToken.None);
            }));

            if (Interlocked.Increment(ref started) == 2)
                await Task.Yield();
            else
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, lifetime.Token);
        await WaitUntilAsync(() => Volatile.Read(ref started) == 2);

        // Act
        Volatile.Write(ref workloads, []);
        var observed = 0;
        var error = await Record.ExceptionAsync(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            while (Volatile.Read(ref cancellationCallbacks) < 2)
                await Task.Delay(10, timeout.Token);

            observed = Volatile.Read(ref cancellationCallbacks);
        });

        // Assert
        releaseCancellation.Set();
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken));

        foreach (var registration in registrations)
            registration.Dispose();

        Assert.Null(error);
        Assert.Equal(2, observed);
    }

    /// <summary>Terminal workload cleanup is bounded even while its shard remains assigned.</summary>
    [Fact]
    public async Task ShouldBoundTerminalCleanupGivenWorkloadIgnoringCancellation()
    {
        // Arrange
        var clock = new ManualTestClock();
        var interval = TimeSpan.FromHours(1);
        var stopTimeout = TimeSpan.FromMinutes(5);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ShardCount = 1,
            ReconciliationInterval = interval,
            PartitionStopTimeout = stopTimeout
        };
        var coordinator = new ShardedWorkloadCoordinator(
            new InMemoryLeaseClient(),
            new SingleWorkerMembership(),
            options,
            clock: clock);
        var broken = new WorkloadIdentity("broken", new TenantId("a"));
        var stuck = new WorkloadIdentity("stuck", new TenantId("a"));
        var terminal = new WorkloadFailureException(broken, 1, new IOException("terminal"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => [broken, stuck], async (identity, _) =>
        {
            if (Interlocked.Increment(ref started) == 2)
                await Task.Yield();

            if (identity == broken)
                throw terminal;

            await release.Task;
        }, lifetime.Token);
        await WaitUntilAsync(() => Volatile.Read(ref started) == 2);
        var openingDelay = await clock.WaitForDelayAsync(lifetime.Token);
        Exception? error;

        // Act
        try
        {
            clock.Advance(interval);
            TimeSpan cleanupDelay;

            do
            {
                cleanupDelay = await clock.WaitForDelayAsync(lifetime.Token)
                    .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

                if (cleanupDelay != stopTimeout)
                    clock.Advance(cleanupDelay);

            } while (cleanupDelay != stopTimeout);

            clock.Advance(cleanupDelay);
            error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3),
                TestContext.Current.CancellationToken));
        }
        finally
        {
            release.TrySetResult();
            await lifetime.CancelAsync();
            _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3),
                TestContext.Current.CancellationToken));
        }

        // Assert
        Assert.Equal(interval, openingDelay);
        Assert.Same(terminal, error);
        var cleanup = Assert.IsAssignableFrom<Exception>(terminal.Data["Portia.CleanupException"]);
        var cleanupErrors = cleanup is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions
            : [cleanup];
        Assert.Contains(cleanupErrors, failure => failure is TimeoutException);
    }

    /// <summary>A terminal workload failure ends coordination, as it ends the host today.</summary>
    [Fact]
    public async Task ShouldPropagateTerminalFailureGivenWorkloadFailureException()
    {
        // Arrange
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(30)) with
        {
            ShardCount = 4,
            ReconciliationInterval = TimeSpan.FromMilliseconds(20)
        };
        var coordinator = new ShardedWorkloadCoordinator(new InMemoryLeaseClient(), new SingleWorkerMembership(), options);
        var broken = new WorkloadIdentity("broken", new TenantId("a"));
        var terminal = new WorkloadFailureException(broken, 1, new IOException("permanent"));

        // Act
        var error = await Record.ExceptionAsync(() => coordinator.RunAsync(
            () => [broken],
            (_, _) => Task.FromException(terminal), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // Assert
        Assert.Same(terminal, error);
    }

    static WorkloadIdentity[] Identities(int tenants, int processors) =>
    [
        .. Enumerable.Range(0, tenants).SelectMany(tenant => Enumerable.Range(0, processors)
            .Select(processor => new WorkloadIdentity($"p{processor}", new TenantId($"t{tenant}"))))
    ];

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!condition())
            await Task.Delay(10, deadline.Token);
    }
}
