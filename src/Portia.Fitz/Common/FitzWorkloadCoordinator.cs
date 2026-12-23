using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed class FitzWorkloadCoordinator(
    ILeaseClient leases,
    FleetRunOptions options,
    ILogger<FleetPartitionRunner>? logger,
    TimeProvider? clock) : IWorkloadCoordinator, IWorkloadPartitionCoordinator, IAdmissionCoordinator, IWorkloadHandoffOptions
{
    public WorkerAdmission? Admission { private get; set; }

    public TimeSpan PartitionStopTimeout => options.PartitionStopTimeout;

    public TimeSpan ReconciliationInterval => options.ReconciliationInterval;

    public Task RunAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        CancellationToken ct = default
    ) => CreateCoordinator().RunAsync(workloads, run, ct);

    public Task RunPartitionsAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<Func<WorkloadPartition>, CancellationToken, Task> run,
        CancellationToken ct = default
    )
    {
        return CreateCoordinator().RunShardsAsync(workloads, (snapshot, token) =>
        {
            ShardedWorkloadCoordinator.ShardWorkloads? previous = null;
            WorkloadPartition? membership = null;
            return run(ReadMembership, token);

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
        new(new FitzPartitionLeaseCompetitor(leases), new FitzFleetMembership(leases), options, logger, clock,
            admission: Admission);
}
