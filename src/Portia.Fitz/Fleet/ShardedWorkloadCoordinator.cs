using System.Collections;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Owns workloads through <see cref="FleetRunOptions.ShardCount" /> shard leases instead of one lease
///     per workload. Holding a shard runs a supervisor that starts the shard's workloads, stops workloads
///     removed from the owned set, and restarts a failed workload on its own without releasing the shard.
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
    TimeProvider? clock = null,
    int? startConcurrency = null,
    WorkerAdmission? admission = null)
{
    // Waiting for a first pass retains its scope-independent notification, cancellation and
    // admission state. Leave excess work in the shard bucket until the worker can make progress.
    const int MaximumQueuedPassesForStartup = 256;
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly int _startCeiling = startConcurrency ?? HostResourceCapacity.EffectiveProcessorCount();
    readonly PassGate _starts = new(startConcurrency ?? HostResourceCapacity.EffectiveProcessorCount());

    internal Task RunAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(run);
        return RunShardsAsync(workloads, (snapshot, token) => SuperviseAsync(snapshot, run, token), ct);
    }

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

    async Task SuperviseAsync(
        Func<ShardWorkloads> snapshot,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        CancellationToken ct
    )
    {
        var running = new Dictionary<WorkloadIdentity, Running>();
        var stopping = new Dictionary<WorkloadIdentity, Running>();
        ShardWorkloads? previous = null;
        IEnumerator<WorkloadIdentity>? candidates = null;
        WorkloadIdentity? pending = null;
        Exception? terminal = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var desired = snapshot();
                var rescan = !ReferenceEquals(desired, previous);

                if (admission is not null)
                {
                    var baseline = Math.Min(_startCeiling, admission.Maximum);
                    var adjusted = (int)Math.Max(1, (long)baseline * admission.ObserveWorker().Target / admission.Maximum);
                    _starts.SetMaximum(adjusted);
                }

                if (rescan)
                {
                    previous = desired;

                    foreach (var (identity, current) in running)
                    {
                        if (desired.Contains(identity))
                            continue;

                        _ = running.Remove(identity);
                        stopping.Add(identity, current);
                    }
                }

                await CancelAsync([.. stopping.Values]).ConfigureAwait(false);

                foreach (var (identity, stopped) in stopping)
                {
                    if (!stopped.Execution.IsCompleted)
                        continue;

                    stopped.Dispose();
                    _ = stopping.Remove(identity);
                    // Membership may have returned while the old callback was still stopping.
                    rescan |= desired.Contains(identity);
                }

                if (rescan)
                {
                    candidates?.Dispose();
                    candidates = desired.GetEnumerator();
                    pending = null;
                }

                var now = _clock.GetUtcNow();
                var deferred = false;
                List<Running>? restarting = null;

                foreach (var current in running.Values)
                {
                    if (!current.Execution.IsCompleted)
                        continue;

                    // A workload returns only when cancelled or failed; a terminal failure ends coordination.
                    if (current.Execution.Exception?.InnerException is WorkloadFailureException terminalWorkload)
                        ExceptionDispatchInfo.Capture(terminalWorkload).Throw();

                    if (current.RestartAt is null)
                    {
                        if (current.Execution.Exception?.InnerException is { } fault)
                        {
                            PortiaTelemetry.RecordRunnerFault(nameof(ShardedWorkloadCoordinator),
                                RunnerFaultStage.Workload, fault, logger);
                        }

                        current.RestartAt = now + Backoff(current.Attempt);
                    }

                    if (current.RestartAt <= now)
                        (restarting ??= []).Add(current);
                }

                if (restarting is not null)
                {
                    foreach (var current in restarting)
                    {
                        if (await TryStartAsync(current.Identity, run, current.Attempt + 1, ct).ConfigureAwait(false)
                            is not { } restarted)
                        {
                            deferred = true;
                            break;
                        }

                        current.Dispose();
                        running[current.Identity] = restarted;
                    }
                }

                // Retain at most one unstarted identity when the worker cannot admit another start.
                while (!deferred && candidates is not null)
                {
                    if (pending is null && !candidates.MoveNext())
                    {
                        candidates.Dispose();
                        candidates = null;
                        break;
                    }

                    var identity = pending ?? candidates.Current;

                    if (running.ContainsKey(identity) || stopping.ContainsKey(identity))
                    {
                        pending = null;
                        continue;
                    }

                    if (await TryStartAsync(identity, run, 1, ct).ConfigureAwait(false) is { } started)
                    {
                        running.Add(identity, started);
                        pending = null;
                    }
                    else
                    {
                        pending = identity;
                        deferred = true;
                    }
                }

                // Keep reconciling removals and observing failures while starts are deferred.
                var interval = deferred && options.ReconciliationInterval > TimeSpan.FromMilliseconds(100)
                    ? TimeSpan.FromMilliseconds(100)
                    : options.ReconciliationInterval;
                await Task.Delay(interval, _clock, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception failure)
        {
            terminal = failure;
        }
        finally
        {
            candidates?.Dispose();
        }


        Running[] remaining = [.. stopping.Values, .. running.Values];

        try
        {
            await StopAsync(remaining).ConfigureAwait(false);
        }
        catch (Exception cleanup)
        {
            if (terminal is null)
                terminal = cleanup;
            else if (!ReferenceEquals(terminal, cleanup))
                ProcessorFailureException.RecordCleanup(terminal, cleanup);
        }

        foreach (var current in remaining.Where(item => item.StopAsync().IsCompleted))
            current.Dispose();

        if (terminal is not null)
            ExceptionDispatchInfo.Capture(terminal).Throw();
    }

    async Task CancelAsync(Running[] runs)
    {
        if (runs.Length == 0)
            return;

        try
        {
            await Task.WhenAll(runs.Select(item => item.CancelAsync())).WaitAsync(
                options.PartitionStopTimeout, _clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new WorkloadTerminationTimeoutException(
                [.. runs.Select(item => item.Identity)], options.PartitionStopTimeout);
        }
    }

    async Task StopAsync(Running[] runs)
    {
        if (runs.Length == 0)
            return;

        try
        {
            await Task.WhenAll(runs.Select(item => item.StopAsync())).WaitAsync(
                options.PartitionStopTimeout, _clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            foreach (var run in runs)
                _ = ObserveLateAsync(run);

            throw new WorkloadTerminationTimeoutException(
                [.. runs.Select(item => item.Identity)], options.PartitionStopTimeout);
        }
    }

    static async Task ObserveLateAsync(Running run)
    {
        try
        {
            await run.StopAsync().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            PortiaTelemetry.RecordRunnerFault(nameof(ShardedWorkloadCoordinator),
                RunnerFaultStage.Cleanup, failure);
        }
        finally
        {
            run.Dispose();
        }
    }

    async ValueTask<Running?> TryStartAsync(
        WorkloadIdentity identity,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        int attempt,
        CancellationToken shard
    )
    {
        // Admit only a bounded number of startup callbacks per worker. The permit covers queueing
        // and the callback's synchronous portion, so lease renewals can run while shards fan out.
        await _starts.EnterAsync(priority: false, shard).ConfigureAwait(false);

        if (admission?.ObserveWorker().Queued >= MaximumQueuedPassesForStartup)
        {
            _starts.Exit();
            return null;
        }

        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shard);
        var execution = Task.Run(() =>
        {
            try
            {
                return run(identity, lifetime.Token);
            }
            finally
            {
                _starts.Exit();
            }
        }, CancellationToken.None);
        return new Running(identity, execution, lifetime, attempt);
    }

    // Restarts back off like lease competition: doubling to a ceiling with the upper half randomized.
    static TimeSpan Backoff(int attempt)
    {
        var ceiling = Math.Min(TimeSpan.FromSeconds(1).Ticks << Math.Min(attempt - 1, 16),
            FleetPartitionRunner.MaximumRetryBackoff.Ticks);
        return TimeSpan.FromTicks(ceiling / 2 + Random.Shared.NextInt64(ceiling / 2));
    }

    sealed class Running : IDisposable
    {
        readonly CancellationTokenSource _lifetime;
        Task? _stop;
        Task? _stopping;

        internal Running(
            WorkloadIdentity identity,
            Task execution,
            CancellationTokenSource lifetime,
            int attempt
        )
        {
            Identity = identity;
            Execution = execution;
            Attempt = attempt;
            _lifetime = lifetime;
        }

        internal WorkloadIdentity Identity { get; }
        internal Task Execution { get; }
        internal int Attempt { get; }
        internal DateTimeOffset? RestartAt { get; set; }

        // Stopping observes the outcome; a fault while stopping was already reported or is cleanup.
        internal Task Observed => Execution.ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        // Only the owning supervisor initiates cancellation and cleanup. Late observers reuse
        // the same stop task after the supervisor's deadline.
        internal Task CancelAsync() => _stopping ??= Task.Run(_lifetime.CancelAsync);
        internal Task StopAsync() => _stop ??= Task.WhenAll(CancelAsync(), Observed);

        public void Dispose() => _lifetime.Dispose();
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
