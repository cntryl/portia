namespace Cntryl.Portia;

sealed class WorkloadTerminationTimeoutException(
    IReadOnlyCollection<WorkloadIdentity> workloads,
    TimeSpan timeout)
    : TimeoutException(
        $"Workload termination timed out after {timeout} for: {string.Join(", ", workloads.Select(item => item.Name))}.")
{
    public IReadOnlyCollection<WorkloadIdentity> Workloads { get; } = workloads;
    public TimeSpan Timeout { get; } = timeout;
}
