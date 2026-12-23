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
        var run = coordinator.RunShardsAsync(() => Volatile.Read(ref membership), async (snapshot, ownership) =>
        {
            ready.SetResult(snapshot);
            await Task.Delay(Timeout.InfiniteTimeSpan, ownership.Stopping);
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

    /// <summary>A worker retains buckets only for shards it owns, even with a large fleet.</summary>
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

    /// <summary>A shard bucket is released when its callback stops.</summary>
    [Fact]
    public void ShouldReleaseShardBucketGivenCallbackStops()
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
        var run = coordinator.RunShardsAsync(() => workloads, async (snapshot, ownership) =>
        {
            foreach (var identity in snapshot())
                started[identity] = 0;

            await Task.Delay(Timeout.InfiniteTimeSpan, ownership.Stopping);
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
