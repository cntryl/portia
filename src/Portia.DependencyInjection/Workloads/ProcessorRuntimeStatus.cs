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
            stallThreshold ?? TimeSpan.FromSeconds(30), ownership);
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

    internal (int Waiting, int Overdue) ObserveHandoffs()
    {
        var waiting = 0;
        var overdue = 0;

        foreach (var item in _owners)
        {
            if (item.Value.ObserveHandoff() is not { } handoff)
                continue;

            waiting++;

            if (handoff.IsOverdue)
                overdue++;
        }

        return (waiting, overdue);
    }
}

sealed class ProcessorRuntimeStatus(
    int attemptLimit, TimeProvider clock, bool isBootstrap, TimeSpan stallThreshold, CancellationToken ownership)
{
    internal bool IsBootstrap { get; } = isBootstrap;
    WorkerAdmission? _admission;
    string[] _dependencies = [];

    ProcessorExecutionStatus _status = new("starting", clock.GetUtcNow(), null, null, "start", null, null, attemptLimit);
    ProcessorExecutionStatus? _journal;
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

    internal void SetJournalWait(
        OperationalJournalWait? wait,
        TimeSpan? handoffTimeout = null,
        DateTimeOffset? observedAt = null
    )
    {
        if (wait is null)
        {
            Volatile.Write(ref _journal, null);
            return;
        }

        ProcessorHandoffStatus? handoff = null;
        var overdue = false;

        if (wait.IsHandoff && handoffTimeout is { } timeout)
        {
            overdue = (observedAt ?? DateTimeOffset.UtcNow) - wait.Since >= timeout;
            handoff = new ProcessorHandoffStatus(wait.Since, wait.Failures, wait.NextRetryAt, timeout, overdue);
        }

        var status = new ProcessorExecutionStatus(overdue ? "waiting_for_handoff" : "waiting_for_journal",
            wait.Since, wait.Transition, wait.Reason, overdue ? "wait_for_previous_owner" : "retry_journal",
            wait.NextRetryAt, wait.Failures, attemptLimit)
        {
            Handoff = handoff
        };
        Volatile.Write(ref _journal, status);
    }

    internal ProcessorHandoffStatus? ObserveHandoff() => ownership.IsCancellationRequested
        ? null
        : CurrentHandoff(Volatile.Read(ref _journal)?.Handoff);

    ProcessorHandoffStatus? CurrentHandoff(ProcessorHandoffStatus? handoff) =>
        handoff is { IsOverdue: false } && clock.GetUtcNow() - handoff.Since >= handoff.Timeout
            ? handoff with { IsOverdue = true }
            : handoff;

    internal ProcessorExecutionStatus? Observe()
    {
        if (ownership.IsCancellationRequested)
        {
            return null;
        }

        var live = Volatile.Read(ref _status);
        var status = Volatile.Read(ref _journal);

        if (status is null)
        {
            status = live;
            var lastActivity = live.LastProgressAt > live.Since ? live.LastProgressAt : live.Since;

            if (live.Phase is "processing" or "loading" or "disposing" or "finalizing" &&
                clock.GetUtcNow() - lastActivity >= stallThreshold)
            {
                status = live with { Phase = "long_running", Reason = "no_recent_progress" };
            }
        }
        else
        {
            status = status with { LastProgressAt = live.LastProgressAt };
        }

        var handoff = CurrentHandoff(status.Handoff);

        if (handoff is { IsOverdue: true } && status.Handoff is { IsOverdue: false })
        {
            status = status with
            {
                Phase = "waiting_for_handoff",
                NextAction = "wait_for_previous_owner",
                Handoff = handoff
            };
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
