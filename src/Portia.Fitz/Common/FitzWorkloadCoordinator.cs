using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed class FitzWorkloadCoordinator(
    ILeaseClient leases,
    FleetRunOptions options,
    ILogger<FleetPartitionRunner>? logger,
    TimeProvider? clock) : IWorkloadPartitionCoordinator
{
    public TimeSpan ReconciliationInterval => options.ReconciliationInterval;

    public Task RunPartitionsAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<Func<WorkloadPartition>, WorkloadOwnership, Task> run,
        CancellationToken ct = default
    )
    {
        return CreateCoordinator().RunShardsAsync(workloads, (snapshot, ownership) =>
        {
            ShardedWorkloadCoordinator.ShardWorkloads? previous = null;
            WorkloadPartition? membership = null;
            return run(ReadMembership, ownership);

            WorkloadPartition ReadMembership()
            {
                var current = snapshot();

                if (!ReferenceEquals(previous, current))
                {
                    previous = current;
                    membership = new WorkloadPartition(current, current.Contains);
                }

                return membership!;
            }
        }, ct);
    }

    ShardedWorkloadCoordinator CreateCoordinator() =>
        new(new FitzPartitionLeaseCompetitor(leases), new FitzFleetMembership(leases), options, logger, clock);
}
