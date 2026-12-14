using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed class FitzWorkloadCoordinator(
    FitzApplicationConnection connection,
    PortiaFitzBuilder configuration,
    ILogger<FleetPartitionRunner>? logger,
    TimeProvider? clock) : IWorkloadCoordinator, IAdmissionCoordinator
{
    public WorkerAdmission? Admission { private get; set; }

    public async Task RunAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        CancellationToken ct = default
    )
    {
        var options = configuration.Fleet ?? new FleetRunOptions
        { MembershipSelector = "lease://portia/portia-members/*" };
        await new ShardedWorkloadCoordinator(new FitzPartitionLeaseCompetitor(connection.Coordination.Lease),
                new FitzFleetMembership(connection.Coordination.Lease)
                {
                    Hints = options.ShareAdmissionHints && Admission is not null
                        ? new FitzAdmissionHints(connection.Client.Kv, Admission, clock ?? TimeProvider.System) : null
                }, options, logger, clock)
            .RunAsync(workloads, run, ct).ConfigureAwait(false);
    }
}
