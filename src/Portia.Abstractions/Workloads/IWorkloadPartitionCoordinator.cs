namespace Cntryl.Portia;

/// <summary>Places workload partitions across workers and maintains their exclusive ownership.</summary>
public interface IWorkloadPartitionCoordinator
{
    /// <summary>Gets how often a running partition refreshes its workload membership.</summary>
    TimeSpan ReconciliationInterval { get; }

    /// <summary>Runs the worker's owned partitions until cancellation or an unrecoverable failure.</summary>
    /// <param name="workloads">Returns the complete current workload snapshot. Its reference changes when membership changes.</param>
    /// <param name="run">
    /// Runs one owned partition. The snapshot function returns the current membership of that partition,
    /// reusing the same object while membership is unchanged. Cancel and await the callback before voluntary release,
    /// and report ownership that ended any other way as lost.
    /// </param>
    /// <param name="ct">Cancels coordination and every held partition.</param>
    /// <returns>The complete coordination lifetime, including callback cleanup.</returns>
    Task RunPartitionsAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<Func<WorkloadPartition>, WorkloadOwnership, Task> run,
        CancellationToken ct = default
    );
}
