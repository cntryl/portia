using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cntryl.Portia;

sealed class WorkerRuntimeReadinessCheck(
    ProcessorRuntimeStatusRegistry? processors = null,
    ScheduleRuntimeStatusRegistry? schedules = null,
    WorkerAdmission? admission = null) : IHealthCheck
{
    // Enough to find the blocker without letting a large tenant fleet grow every probe response.
    const int NamedBootstraps = 5;

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bootstraps = processors?.ObserveBootstraps() ?? [];
        var incomplete = bootstraps.Count(pair => pair.Value.Phase != "completed");
        var failed = bootstraps.Count(pair => pair.Value.Phase == "failed");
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
            ["schedule_routes_observed"] = observedRoutes,
            ["schedule_routes_truncated"] = overflow?.ObservedAt is not null,
            ["schedule_completed"] = scheduleStates.Sum(state => state.CompletedFirings),
            ["schedule_skipped"] = scheduleStates.Sum(state => state.SkippedFirings),
            ["schedule_lost"] = scheduleStates.Sum(state => state.LostFirings)
        };

        // Tenant identifiers stay out of probe responses. The worker log names the tenant.
        var blockers = bootstraps.Where(pair => pair.Value.Phase != "completed")
            .OrderBy(pair => pair.Value.Phase != "failed").ThenBy(pair => pair.Value.Since)
            .ThenBy(pair => pair.Key.Name, StringComparer.Ordinal).Take(NamedBootstraps);
        var number = 0;

        foreach (var (identity, status, elapsed) in blockers)
        {
            var prefix = $"bootstrap_{++number}_";
            var waiting = status.Phase is "retry_wait" or "pending" or "failed";
            data[prefix + "name"] = identity.Name;
            data[prefix + "phase"] = status.Phase;
            data[prefix + "attempt"] = (status.Failures ?? 0) + (waiting ? 0 : 1);
            data[prefix + "elapsed_seconds"] = elapsed.TotalSeconds;

            if (status.Since is { } since)
                data[prefix + "since"] = since;

            if (status.Stage is not null)
                data[prefix + "stage"] = status.Stage;

            if (status.Reason is not null)
                data[prefix + "reason"] = status.Reason;
        }

        if (admission is not null)
        {
            var worker = admission.ObserveWorker();
            data["worker_admission_target"] = worker.Target;
            data["worker_admission_paused"] = worker.Target == 0;
            data["worker_admission_maximum"] = worker.Maximum;
            data["worker_admission_in_flight"] = worker.InFlight;
            data["worker_admission_retained"] = admission.RetainedPasses;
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
