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

    internal (WorkloadIdentity Key, ProcessorExecutionStatus Value, TimeSpan Elapsed)[] ObserveBootstraps()
    {
        var observed = new List<(WorkloadIdentity, ProcessorExecutionStatus, TimeSpan)>();

        foreach (var pair in _owners)
        {
            if (!pair.Value.IsBootstrap || pair.Value.Observe(out var elapsed) is not { } status)
                continue;

            observed.Add((pair.Key, status, elapsed));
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

    Observation _observation = new(
        new ProcessorExecutionStatus("starting", clock.GetUtcNow(), null, null, "start", null, null, attemptLimit),
        clock.GetTimestamp());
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
        var previous = Volatile.Read(ref _observation);
        var status = new ProcessorExecutionStatus(phase, clock.GetUtcNow(), stage, reason, next, retryAt, failures,
            attemptLimit)
        {
            LastProgressAt = previous.Status.LastProgressAt
        };
        Volatile.Write(ref _observation, new Observation(status, clock.GetTimestamp(), previous.Progress));
    }

    internal void ObserveProcessing(string stage)
    {
        var status = Volatile.Read(ref _observation).Status;

        if (status.Phase != "processing" || status.Stage != stage)
            Set("processing", stage, next: "continue_processing");
    }

    internal void RecordProgress()
    {
        var previous = Volatile.Read(ref _observation);
        Volatile.Write(ref _observation, previous with
        {
            Status = previous.Status with { LastProgressAt = clock.GetUtcNow() },
            Progress = clock.GetTimestamp()
        });
    }

    internal ProcessorExecutionStatus? Observe() => Observe(out _);

    internal ProcessorExecutionStatus? Observe(out TimeSpan elapsed)
    {
        elapsed = TimeSpan.Zero;

        if (ownership.IsCancellationRequested)
            return null;

        var observed = Volatile.Read(ref _observation);
        var status = observed.Status;
        var now = clock.GetTimestamp();
        elapsed = clock.GetElapsedTime(observed.Since, now);
        var lastActivity = Math.Max(observed.Since, observed.Progress ?? observed.Since);

        if (status.Phase is "processing" or "loading" or "disposing" &&
            clock.GetElapsedTime(lastActivity, now) >= stallThreshold)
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

    // Keep the operator's UTC timestamps together with the monotonic values used to measure stalls.
    sealed record Observation(ProcessorExecutionStatus Status, long Since, long? Progress = null);
}
