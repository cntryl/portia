namespace Cntryl.Portia;

static class OperationalIncidentEvidence
{
    const string Expired = "incident evidence expired";
    const string Released = "incident evidence released after resolution";

    internal static OperationalProcessorState AfterTransition(
        OperationalProcessorState before,
        OperationalProcessorState after,
        OperationalOptions options
    ) =>
        options.IncidentEvidenceRetention is not null && before.Block is { } block && after.Block != block
        && after.BlockClearance?.Reason != OperationalBlockClearanceReason.InterruptedRepairScheduledForReplay
            ? Release(after, block.AttemptId, Released)
            : after;

    internal static OperationalProcessorState Expire(
        OperationalProcessorState state,
        OperationalOptions options,
        DateTimeOffset now
    )
    {
        if (options.IncidentEvidenceRetention is not { } lifetime || state.Block is not { } block)
            return state;

        var attempt = state.Attempts.SingleOrDefault(attempt => attempt.Id == block.AttemptId);

        // A live repair needs the accepted source set until the owner commits its outcome.
        if (attempt?.CompletedAt is not { } failedAt || now - failedAt < lifetime || attempt.Coverage == Expired ||
            state.Repairs.Any(repair => repair.Status == OperationalRepairStatuses.Running &&
                state.Plans.Any(plan => plan.Id == repair.PlanId && plan.FailedAttemptId == block.AttemptId)))
        {
            return state;
        }

        return Release(state, block.AttemptId, Expired);
    }

    static OperationalProcessorState Release(OperationalProcessorState state, Guid attemptId, string coverage)
    {
        var discardedPlans = state.Plans.Where(plan => plan.FailedAttemptId == attemptId)
            .Select(plan => plan.Id).ToHashSet();
        return state with
        {
            Attempts = state.Attempts.Select(attempt => attempt.Id == attemptId
                ? attempt with
                {
                    Sources = [],
                    Trace = [],
                    Coverage = coverage,
                    Topology = new ApplicationTopology([], [], coverage),
                    FailureDetail = null
                }
                : attempt).ToArray(),
            Plans = state.Plans.Where(plan => !discardedPlans.Contains(plan.Id)).ToArray(),
            Approvals = state.Approvals.Where(approval => !discardedPlans.Contains(approval.PlanId)).ToArray(),
            Repairs = state.Repairs.Select(repair => discardedPlans.Contains(repair.PlanId)
                    && repair.Status == OperationalRepairStatuses.Queued
                ? repair with { Status = OperationalRepairStatuses.Invalidated }
                : repair).ToArray()
        };
    }
}
