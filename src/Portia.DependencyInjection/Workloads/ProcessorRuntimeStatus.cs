using System.Collections.Concurrent;

namespace Cntryl.Portia;

sealed class ProcessorRuntimeStatusRegistry
{
    readonly ConcurrentDictionary<WorkloadIdentity, ProcessorRuntimeStatus> _owners = new();

    internal ProcessorRuntimeStatus Start(
        WorkloadIdentity identity,
        int attemptLimit,
        TimeProvider clock,
        CancellationToken ownership,
        bool bootstrap = false,
        TimeSpan? stallThreshold = null
    )
    {
        var observed = new ProcessorRuntimeStatus(attemptLimit, clock, bootstrap,
            stallThreshold ?? ProcessorRuntimeStatus.DefaultStallThreshold, ownership);
        _owners[identity] = observed;
        return observed;
    }

    internal void End(WorkloadIdentity identity, ProcessorRuntimeStatus status)
        => _ = _owners.TryRemove(new KeyValuePair<WorkloadIdentity, ProcessorRuntimeStatus>(identity, status));

    internal ProcessorExecutionStatus? Observe(WorkloadIdentity identity)
        => _owners.TryGetValue(identity, out var status) ? status.Observe() : null;

    internal KeyValuePair<WorkloadIdentity, ProcessorExecutionStatus>[] ObserveBootstraps()
    {
        var observed = new List<KeyValuePair<WorkloadIdentity, ProcessorExecutionStatus>>();

        foreach (var pair in _owners)
        {
            if (!pair.Value.IsBootstrap || pair.Value.Observe() is not { } status)
                continue;

            observed.Add(new KeyValuePair<WorkloadIdentity, ProcessorExecutionStatus>(pair.Key, status));
        }

        return [.. observed];
    }


}

sealed class ProcessorRuntimeStatus(
    int attemptLimit, TimeProvider clock, bool isBootstrap, TimeSpan stallThreshold, CancellationToken ownership)
{
    internal static readonly TimeSpan DefaultStallThreshold = TimeSpan.FromSeconds(30);

    internal bool IsBootstrap { get; } = isBootstrap;
    WorkerAdmission? _admission;
    string[] _dependencies = [];

    ProcessorExecutionStatus _status = new("starting", clock.GetUtcNow(), null, null, "start", null, null, attemptLimit);
    int _permitHeld;

    internal void SetAdmission(WorkerAdmission admission, string[] dependencies)
    {
        _dependencies = dependencies;
        Volatile.Write(ref _admission, admission);
    }

    internal void SetPermit(bool held) => Volatile.Write(ref _permitHeld, held ? 1 : 0);

    internal void Set(
        string phase,
        string? stage = null,
        string? reason = null,
        string? next = null,
        DateTimeOffset? retryAt = null,
        int? failures = null
    )
    {
        var progress = Volatile.Read(ref _status).LastProgressAt;
        Volatile.Write(ref _status,
            new ProcessorExecutionStatus(phase, clock.GetUtcNow(), stage, reason, next, retryAt, failures, attemptLimit)
            {
                LastProgressAt = progress
            });
    }

    internal void ObserveProcessing(string stage)
    {
        var status = Volatile.Read(ref _status);

        if (status.Phase != "processing" || status.Stage != stage)
            Set("processing", stage, next: "continue_processing");
    }

    internal void RecordProgress() => Volatile.Write(ref _status,
        Volatile.Read(ref _status) with { LastProgressAt = clock.GetUtcNow() });

    internal ProcessorExecutionStatus? Observe()
    {
        if (ownership.IsCancellationRequested)
        {
            return null;
        }

        var status = Volatile.Read(ref _status);
        var lastActivity = status.LastProgressAt > status.Since ? status.LastProgressAt : status.Since;

        if (status.Phase is "processing" or "loading" or "disposing" &&
            clock.GetUtcNow() - lastActivity >= stallThreshold)
        {
            status = status with { Phase = "long_running", Reason = "no_recent_progress" };
        }

        var admission = Volatile.Read(ref _admission);

        return status with
        {
            Admission = admission?.Observe(_dependencies) ?? status.Admission,
            WorkerAdmission = admission?.ObserveWorker(),
            HoldsPermit = Volatile.Read(ref _permitHeld) != 0
        };
    }
}
