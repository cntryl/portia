using System.Collections;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Owns workloads through <see cref="FleetRunOptions.ShardCount" /> shard leases.
///     Each lease receives an independent callback and a lazy membership snapshot.
/// </summary>
/// <remarks>
///     A lease places and cancels work; it does not fence data. Durable writes stay fenced per workload by
///     checkpoint and journal compare-exchange. Losing a shard cancels every workload in it, and the shard
///     callback returns only after they stop, within <see cref="FleetRunOptions.PartitionStopTimeout" />.
/// </remarks>
sealed class ShardedWorkloadCoordinator(
    IPartitionLeaseCompetitor leases,
    IFleetMembership membership,
    FleetRunOptions options,
    ILogger<FleetPartitionRunner>? logger = null,
    TimeProvider? clock = null)
{
    readonly TimeProvider _clock = clock ?? TimeProvider.System;

    internal Task RunShardsAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<Func<ShardWorkloads>, CancellationToken, Task> run,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(workloads);
        ArgumentNullException.ThrowIfNull(run);
        var routes = Enumerable.Range(0, options.ShardCount)
            .Select(shard => FitzWorkloadShards.Route(options, shard)).ToArray();
        var shards = routes.Select((route, shard) => (route, shard))
            .ToDictionary(item => item.route, item => item.shard, StringComparer.Ordinal);
        var buckets = new ShardBuckets(workloads, options.ShardCount);
        var fleet = new FleetPartitionRunner(leases, membership, logger, _clock);
        return fleet.RunAsync(routes, RunOwnedShardAsync, options, ct);

        async Task RunOwnedShardAsync(string route, CancellationToken token)
        {
            var shard = shards[route];

            try
            {
                await run(() => buckets.Get(shard), token).ConfigureAwait(false);
            }
            finally
            {
                buckets.Release(shard);
            }
        }
    }

    /// <summary>Builds buckets on demand and releases each one when its shard supervisor stops.</summary>
    internal sealed class ShardBuckets(Func<IReadOnlyCollection<WorkloadIdentity>> workloads, int shardCount)
    {
        readonly Lock _gate = new();
        readonly Dictionary<TenantId, int> _tenantShards = [];
        IReadOnlyCollection<WorkloadIdentity>? _source;
        Dictionary<int, ShardWorkloads> _buckets = [];

        internal int CachedShardCount
        {
            get
            {
                lock (_gate)
                    return _buckets.Count;
            }
        }

        internal void Release(int shard)
        {
            lock (_gate)
            {
                _ = _buckets.Remove(shard);

                if (_buckets.Count == 0)
                {
                    _tenantShards.Clear();
                    _source = null;
                }
            }
        }

        internal ShardWorkloads Get(int shard)
        {
            lock (_gate)
            {
                // Serialize reading and bucketing the snapshot so a slower caller cannot reinstall an older set.
                var current = workloads();
                var names = (current as WorkloadIdentitySnapshot)?.TenantWorkloadNames;

                if (!ReferenceEquals(current, _source))
                {
                    // Publish new sets so supervisors can still read sets returned on a prior pass.
                    var next = _buckets.Keys.ToDictionary(key => key, _ => new ShardWorkloads(names));
                    _ = next.TryAdd(shard, new ShardWorkloads(names));
                    _tenantShards.Clear();
                    Fill(current, next);
                    _buckets = next;
                    _source = current;
                }

                if (_buckets.TryGetValue(shard, out var bucket))
                    return bucket;

                bucket = new ShardWorkloads(names);
                Fill(current, new Dictionary<int, ShardWorkloads> { [shard] = bucket });
                _buckets.Add(shard, bucket);
                return bucket;
            }
        }

        void Fill(IReadOnlyCollection<WorkloadIdentity> current, Dictionary<int, ShardWorkloads> requested)
        {
            if (current is WorkloadIdentitySnapshot compact)
            {
                foreach (var identity in compact.GlobalIdentities)
                {
                    var shard = FitzWorkloadShards.Shard(identity, shardCount);

                    if (requested.TryGetValue(shard, out var globalBucket))
                        globalBucket.Add(identity);
                }

                foreach (var tenant in compact.ActiveTenants)
                {
                    var shard = TenantShard(tenant.Id);

                    if (requested.TryGetValue(shard, out var tenantBucket))
                        tenantBucket.Add(tenant.Id);
                }

                return;
            }

            foreach (var identity in current)
            {
                var target = identity.Tenant is { } tenant
                    ? TenantShard(tenant)
                    : FitzWorkloadShards.Shard(identity, shardCount);

                if (requested.TryGetValue(target, out var bucket))
                    bucket.Add(identity);
            }
        }

        int TenantShard(TenantId tenant)
        {
            if (_tenantShards.TryGetValue(tenant, out var shard))
                return shard;

            shard = FitzWorkloadShards.Shard(tenant, shardCount);
            _tenantShards.Add(tenant, shard);
            return shard;
        }
    }

    // Published by ShardBuckets after filling. The tenant-by-processor product stays lazy.
    internal sealed class ShardWorkloads(IReadOnlySet<string>? names) : IReadOnlyCollection<WorkloadIdentity>
    {
        readonly HashSet<WorkloadIdentity> _explicit = [];
        readonly HashSet<TenantId> _tenants = [];

        public int Count => checked(_explicit.Count + _tenants.Count * (names?.Count ?? 0));

        internal void Add(WorkloadIdentity identity) => _ = _explicit.Add(identity);
        internal void Add(TenantId tenant) => _ = _tenants.Add(tenant);

        internal bool Contains(WorkloadIdentity identity) => _explicit.Contains(identity) ||
            identity.Tenant is { } tenant && names?.Contains(identity.Name) == true && _tenants.Contains(tenant);

        public IEnumerator<WorkloadIdentity> GetEnumerator()
        {
            foreach (var identity in _explicit)
                yield return identity;

            if (names is null)
                yield break;

            foreach (var tenant in _tenants)
            {
                foreach (var name in names)
                    yield return new WorkloadIdentity(name, tenant);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
