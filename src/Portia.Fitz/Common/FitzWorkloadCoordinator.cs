using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed class FitzWorkloadCoordinator(
    FitzApplicationConnection connection,
    PortiaFitzBuilder configuration,
    ILogger<FleetPartitionRunner>? logger,
    TimeProvider? clock) : IWorkloadCoordinator
{
    public async Task RunAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        CancellationToken ct = default
    )
    {
        await connection.StartAsync(ct).ConfigureAwait(false);
        var options = configuration.Fleet ?? new FleetRunOptions
        { MembershipSelector = "lease://portia/portia-members/*" };
        await new ShardedWorkloadCoordinator(new FitzPartitionLeaseCompetitor(connection.Coordination.Lease),
                new FitzFleetMembership(connection.Coordination.Lease), options, logger, clock)
            .RunAsync(workloads, run, ct).ConfigureAwait(false);
    }
}
