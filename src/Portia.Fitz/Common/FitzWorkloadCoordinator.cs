using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed class FitzWorkloadCoordinator(
    FitzApplicationConnection connection,
    PortiaFitzBuilder configuration,
    ILogger<FleetPartitionRunner>? logger,
    TimeProvider? clock) : IWorkloadCoordinator, IWorkloadPartitionCoordinator, IAdmissionCoordinator, IWorkloadHandoffOptions
{
    public WorkerAdmission? Admission { private get; set; }

    public TimeSpan PartitionStopTimeout => configuration.Fleet?.PartitionStopTimeout ?? TimeSpan.FromSeconds(30);

    public TimeSpan ReconciliationInterval => Options.ReconciliationInterval;

    FleetRunOptions Options => configuration.Fleet ?? new FleetRunOptions
    { MembershipSelector = "lease://portia/portia-members/*" };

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

    ShardedWorkloadCoordinator CreateCoordinator()
    {
        var options = Options;
        return new ShardedWorkloadCoordinator(new FitzPartitionLeaseCompetitor(connection.Coordination.Lease),
                new FitzFleetMembership(connection.Coordination.Lease)
                {
                    Hints = options.ShareAdmissionHints && Admission is not null
                        ? new FitzAdmissionHints(connection.Client.Kv, Admission, clock ?? TimeProvider.System,
                            connection.Client is FitzClient fitz ? fitz.Config.MaxFrameSize : FitzLimits.MaxFrameSize)
                        : null
                }, options, logger, clock, admission: Admission);
    }
}
