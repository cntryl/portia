namespace Cntryl.Portia;

/// <summary>
///     Reports which tenants are active and notifies as tenants are added or removed — the tenant
///     control plane, orthogonal to fleet distribution (which worker a component runs on). Each
///     worker runs the same code and can start or stop a per-tenant component for any tenant; this
///     is what decides which tenants that particular worker is currently doing it for.
/// </summary>
public interface ITenantDirectory
{
    /// <summary>
    ///     Gets a complete snapshot of the tenants active right now. Callers may read this again to
    ///     reconcile after <see cref="WatchAsync" /> is interrupted; every read must include tenants
    ///     whose state has not changed since a prior read, not only newly observed changes.
    /// </summary>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>The currently active tenants.</returns>
    IAsyncEnumerable<TenantId> GetActiveTenantsAsync(CancellationToken ct = default);

    /// <summary>Confirms whether the application currently serves the tenant.</summary>
    /// <param name="tenant">The request tenant to look up.</param>
    /// <param name="ct">A token that can cancel the lookup.</param>
    /// <returns>The tenant's participation, or unknown when it cannot be confirmed.</returns>
    async ValueTask<TenantParticipation> GetParticipationAsync(TenantId tenant, CancellationToken ct = default)
    {
        var active = false;

        await foreach (var member in GetActiveTenantsAsync(ct).WithCancellation(ct).ConfigureAwait(false))
            active |= member == tenant;

        ct.ThrowIfCancellationRequested();
        return active ? TenantParticipation.Active : TenantParticipation.Inactive;
    }

    /// <summary>
    ///     Gets tenant lifecycle changes with independent progress for each enumeration. A watch
    ///     may begin with current membership updates to reconcile a preceding snapshot; consumers
    ///     must treat additions and removals idempotently. Runs until cancellation is requested.
    /// </summary>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>Tenant lifecycle changes in the order they occur.</returns>
    IAsyncEnumerable<TenantLifecycleChange> WatchAsync(CancellationToken ct = default);
}
