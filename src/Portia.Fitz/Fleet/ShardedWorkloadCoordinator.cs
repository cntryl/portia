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
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly int _startCeiling = startConcurrency ?? Environment.ProcessorCount;
    readonly PassGate _starts = new(startConcurrency ?? Environment.ProcessorCount);

    internal Task RunAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<WorkloadIdentity, CancellationToken, Task> run,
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
        return fleet.RunAsync(routes, (route, token) => SuperviseAsync(shards[route], buckets, run, token), options, ct);
    }

    async Task SuperviseAsync(
        int shard,
        ShardBuckets buckets,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        CancellationToken ct
    )
    {
        var running = new Dictionary<WorkloadIdentity, Running>();
        var stopping = new List<Running>();
        Exception? terminal = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var desired = buckets.Get(shard);

                if (admission is not null)
                {
                    var baseline = Math.Min(_startCeiling, admission.Maximum);
                    var adjusted = (int)Math.Max(1, (long)baseline * admission.ObserveWorker().Target / admission.Maximum);
                    _starts.SetMaximum(adjusted);
                }

                foreach (var (identity, current) in running.ToArray())
                {
                    if (desired.Contains(identity))
                        continue;

                    _ = running.Remove(identity);
                    stopping.Add(current);
                }

                await CancelAsync([.. stopping]).ConfigureAwait(false);

                foreach (var stopped in stopping.Where(item => item.Execution.IsCompleted).ToArray())
                {
                    stopped.Dispose();
                    _ = stopping.Remove(stopped);
                }


                var now = _clock.GetUtcNow();

                foreach (var identity in desired)
                {
                    if (running.TryGetValue(identity, out var current))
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

                        if (current.RestartAt > now)
                            continue;

                        var restarted = await StartAsync(identity, run, current.Attempt + 1, ct).ConfigureAwait(false);
                        current.Dispose();
                        running[identity] = restarted;
                        continue;
                    }

                    running[identity] = await StartAsync(identity, run, 1, ct).ConfigureAwait(false);
                }


                await Task.Delay(options.ReconciliationInterval, _clock, ct).ConfigureAwait(false);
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
            buckets.Release(shard);
        }


        try
        {
            stopping.AddRange(running.Values);
            await StopAsync([.. stopping]).ConfigureAwait(false);
        }
        catch (Exception cleanup)
        {
            if (terminal is null)
                terminal = cleanup;
            else if (!ReferenceEquals(terminal, cleanup))
                ProcessorFailureException.RecordCleanup(terminal, cleanup);
        }

        foreach (var current in stopping.Where(item => item.StopAsync().IsCompleted))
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

    async ValueTask<Running> StartAsync(
        WorkloadIdentity identity,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        int attempt,
        CancellationToken shard
    )
    {
        // Admit only a bounded number of startup callbacks per worker. The permit covers queueing
        // and the callback's synchronous portion, so lease renewals can run while shards fan out.
        await _starts.EnterAsync(priority: false, shard).ConfigureAwait(false);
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
        readonly Lazy<Task> _stop;
        readonly Lazy<Task> _stopping;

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
            _stopping = new(() => Task.Run(() => _lifetime.CancelAsync()));
            _stop = new(() => Task.WhenAll(CancelAsync(), Observed));
        }

        internal WorkloadIdentity Identity { get; }
        internal Task Execution { get; }
        internal int Attempt { get; }
        internal DateTimeOffset? RestartAt { get; set; }

        // Stopping observes the outcome; a fault while stopping was already reported or is cleanup.
        internal Task Observed => Execution.ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        internal Task CancelAsync() => _stopping.Value;
        internal Task StopAsync() => _stop.Value;

        public void Dispose() => _lifetime.Dispose();
    }

    /// <summary>Builds buckets on demand and releases each one when its shard supervisor stops.</summary>
    internal sealed class ShardBuckets(Func<IReadOnlyCollection<WorkloadIdentity>> workloads, int shardCount)
    {
        readonly Lock _gate = new();
        readonly Dictionary<TenantId, int> _tenantShards = [];
        IReadOnlyCollection<WorkloadIdentity>? _source;
        readonly Dictionary<int, HashSet<WorkloadIdentity>> _buckets = [];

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
                    _tenantShards.Clear();
            }
        }

        internal HashSet<WorkloadIdentity> Get(int shard)
        {
            lock (_gate)
            {
                // Serialize reading and bucketing the snapshot so a slower caller cannot reinstall an older set.
                var current = workloads();

                if (!ReferenceEquals(current, _source))
                {
                    _buckets.Clear();
                    _tenantShards.Clear();
                    _source = current;
                }

                if (_buckets.TryGetValue(shard, out var bucket))
                    return bucket;

                bucket = [];

                foreach (var identity in current)
                {
                    // Tenant-affine placement needs only one hash per tenant in this snapshot.
                    var target = identity.Tenant is { } tenant
                        ? TenantShard(tenant, identity)
                        : FitzWorkloadShards.Shard(identity, shardCount);

                    if (target == shard)
                        _ = bucket.Add(identity);
                }

                _buckets.Add(shard, bucket);
                return bucket;
            }
        }

        int TenantShard(TenantId tenant, WorkloadIdentity identity)
        {
            if (_tenantShards.TryGetValue(tenant, out var shard))
                return shard;

            shard = FitzWorkloadShards.Shard(identity, shardCount);
            _tenantShards.Add(tenant, shard);
            return shard;
        }
    }
}
