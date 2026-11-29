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
    TimeProvider? clock = null)
{
    readonly TimeProvider _clock = clock ?? TimeProvider.System;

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

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var desired = buckets.Get(shard);

                foreach (var (identity, current) in running.ToArray())
                {
                    if (desired.Contains(identity))
                        continue;

                    _ = running.Remove(identity);
                    await current.CancelAsync().ConfigureAwait(false);
                    stopping.Add(current);
                }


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
                        if (current.Execution.Exception?.InnerException is WorkloadFailureException terminal)
                            ExceptionDispatchInfo.Capture(terminal).Throw();

                        if (current.RestartAt is null)
                        {
                            if (current.Execution.Exception?.InnerException is { } fault)
                                PortiaTelemetry.RecordRunnerFault(nameof(ShardedWorkloadCoordinator),
                                    RunnerFaultStage.Workload, fault, logger);

                            current.RestartAt = now + Backoff(current.Attempt);
                        }

                        if (current.RestartAt > now)
                            continue;

                        current.Dispose();
                        running[identity] = Start(identity, run, current.Attempt + 1, ct);
                        continue;
                    }

                    running[identity] = Start(identity, run, 1, ct);
                }


                await Task.Delay(options.ReconciliationInterval, _clock, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var current in running.Values)
                await current.CancelAsync().ConfigureAwait(false);

            stopping.AddRange(running.Values);
            await Task.WhenAll(stopping.Select(item => item.Observed)).ConfigureAwait(false);

            foreach (var current in stopping)
                current.Dispose();
        }
    }

    static Running Start(
        WorkloadIdentity identity,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        int attempt,
        CancellationToken shard
    )
    {
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shard);
        return new Running(Task.Run(() => run(identity, lifetime.Token), CancellationToken.None), lifetime, attempt);
    }

    // Restarts back off like lease competition: doubling to a ceiling with the upper half randomized.
    static TimeSpan Backoff(int attempt)
    {
        var ceiling = Math.Min(TimeSpan.FromSeconds(1).Ticks << Math.Min(attempt - 1, 16),
            FleetPartitionRunner.MaximumRetryBackoff.Ticks);
        return TimeSpan.FromTicks(ceiling / 2 + Random.Shared.NextInt64(ceiling / 2));
    }

    sealed class Running(Task execution, CancellationTokenSource lifetime, int attempt) : IDisposable
    {
        internal Task Execution { get; } = execution;
        internal int Attempt { get; } = attempt;
        internal DateTimeOffset? RestartAt { get; set; }

        // Stopping observes the outcome; a fault while stopping was already reported or is cleanup.
        internal Task Observed => Execution.ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        internal Task CancelAsync() => lifetime.CancelAsync();

        public void Dispose() => lifetime.Dispose();
    }

    /// <summary>Groups the owned workloads by shard, recomputed only when the owned set changes.</summary>
    sealed class ShardBuckets(Func<IReadOnlyCollection<WorkloadIdentity>> workloads, int shardCount)
    {
        readonly Lock _gate = new();
        IReadOnlyCollection<WorkloadIdentity>? _source;
        HashSet<WorkloadIdentity>[] _buckets = [];

        internal HashSet<WorkloadIdentity> Get(int shard)
        {
            var current = workloads();

            lock (_gate)
            {
                if (!ReferenceEquals(current, _source))
                {
                    var buckets = new HashSet<WorkloadIdentity>[shardCount];

                    for (var index = 0; index < shardCount; index++)
                        buckets[index] = [];

                    foreach (var identity in current)
                        _ = buckets[FitzWorkloadShards.Shard(identity, shardCount)].Add(identity);

                    _buckets = buckets;
                    _source = current;
                }

                return _buckets[shard];
            }
        }
    }
}
