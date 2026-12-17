using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cntryl.Portia;

sealed class WorkerRuntimeReadinessCheck(
    ProcessorRuntimeStatusRegistry? processors = null,
    ScheduleRuntimeStatusRegistry? schedules = null,
    WorkerAdmission? admission = null) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bootstraps = processors?.ObserveBootstraps() ?? [];
        var incomplete = bootstraps.Count(pair => pair.Value.Phase != "completed");
        var failed = bootstraps.Count(pair => pair.Value.Phase == "failed");
        var handoffs = processors?.ObserveHandoffs() ?? default;
        var scheduleStates = schedules?.ObserveAll() ?? [];
        var overflow = schedules?.ObserveOverflow();
        var observedRoutes = scheduleStates.Count(state => state.ObservedAt is not null);

        if (overflow?.ObservedAt is not null)
            scheduleStates = [.. scheduleStates, overflow];

        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["bootstrap_assigned"] = bootstraps.Length,
            ["bootstrap_incomplete"] = incomplete,
            ["bootstrap_failed"] = failed,
            ["handoff_waiting"] = handoffs.Waiting,
            ["handoff_overdue"] = handoffs.Overdue,
            ["schedule_routes_observed"] = observedRoutes,
            ["schedule_routes_truncated"] = overflow?.ObservedAt is not null,
            ["schedule_completed"] = scheduleStates.Sum(state => state.CompletedFirings),
            ["schedule_skipped"] = scheduleStates.Sum(state => state.SkippedFirings),
            ["schedule_lost"] = scheduleStates.Sum(state => state.LostFirings)
        };

        if (admission is not null)
        {
            var worker = admission.ObserveWorker();
            data["worker_admission_target"] = worker.Target;
            data["worker_admission_maximum"] = worker.Maximum;
            data["worker_admission_in_flight"] = worker.InFlight;
            data["worker_admission_queued"] = worker.Queued;
            data["worker_admission_reason"] = worker.Reason;
            data["worker_admission_adjusted_at"] = worker.AdjustedAt;
        }

        var lastSuccess = scheduleStates.Where(state => state.LastSuccessAt is not null)
            .Select(state => state.LastSuccessAt).Max();

        if (lastSuccess is not null)
            data["schedule_last_success_at"] = lastSuccess.Value;

        var result = incomplete > 0
            ? HealthCheckResult.Unhealthy("Assigned bootstraps have not completed.", data: data)
            : HealthCheckResult.Healthy("Assigned bootstraps have completed.", data);
        return Task.FromResult(result);
    }
}
