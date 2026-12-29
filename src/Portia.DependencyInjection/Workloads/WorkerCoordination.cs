namespace Cntryl.Portia;

// Decides which workloads this worker runs, through the one coordinator the application registered.
sealed class WorkerCoordination
{
    readonly IWorkloadCoordinator? _coordinator;
    readonly IWorkloadPartitionCoordinator? _partitions;

    WorkerCoordination(IWorkloadCoordinator? coordinator, IWorkloadPartitionCoordinator? partitions)
    {
        _coordinator = coordinator;
        _partitions = partitions;
    }

    internal static WorkerCoordination Select(
        IEnumerable<IWorkloadCoordinator> workloadCoordinators,
        IEnumerable<IWorkloadPartitionCoordinator> partitionCoordinators
    )
    {
        IWorkloadPartitionCoordinator[] partitions = [.. partitionCoordinators];
        IWorkloadCoordinator[] coordinators = [.. workloadCoordinators.Where(coordinator =>
            !partitions.Any(item => ReferenceEquals(item, coordinator)))];
        var coordinatorCount = coordinators.Length + partitions.Length;

        if (coordinatorCount != 1)
        {
            throw new InvalidOperationException(
                $"Portia workers require exactly one '{nameof(IWorkloadPartitionCoordinator)}' or '{nameof(IWorkloadCoordinator)}' but found {coordinatorCount}. " +
                "Register a distributed coordinator such as AddFitz(...), " +
                $"or call {nameof(PortiaBuilder.UseSingleProcessWorkloads)}() when exactly one worker replica runs.");
        }

        var partition = partitions.SingleOrDefault();

        if (partition is { ReconciliationInterval: var interval } &&
            (interval <= TimeSpan.Zero || interval > TimeSpan.FromMilliseconds(uint.MaxValue - 1)))
        {
            throw new InvalidOperationException("The workload partition reconciliation interval must be positive and fit in a timer.");
        }

        return new WorkerCoordination(coordinators.SingleOrDefault(), partition);
    }

    internal async Task RunAsync(
        ActiveWorkloadRegistry workloads,
        PassGate turns,
        RecentWork? recent,
        TimeProvider clock,
        CancellationToken ct
    )
    {
        if (_partitions is { } shards)
        {
            var dispatcher = new ShardDispatch(turns, clock, shards.ReconciliationInterval, recent);
            Func<WorkloadIdentity, bool>? announced = workloads.HasAnnounced ? workloads.IsAnnounced : null;
            await shards.RunPartitionsAsync(workloads.Snapshot, (snapshot, ownership) => dispatcher.RunAsync(snapshot,
                (identity, wake, _) => workloads.TryResolve(identity, out var registration)
                    ? registration.Assign!(identity, wake, ownership)
                    : null,
                ownership.Stopping, announced), ct).ConfigureAwait(false);
            return;
        }

        await _coordinator!.RunAsync(
            workloads.Snapshot,
            (identity, token) => workloads.TryResolve(identity, out var registration)
                ? registration.Run(identity, token)
                : Task.CompletedTask, ct).ConfigureAwait(false);
    }
}
