namespace Acme.Accounts.Core.Features.Accounts.Aggregates;

/// <summary>Establishes the owner of an account.</summary>
public sealed class Account : Aggregate
{
    /// <summary>Creates an account aggregate for the given tenant and account identity.</summary>
    public Account(TenantId tenant, Uuid id) : base(id, StreamFor(tenant, id))
    {
        On<AccountOpened>(opened =>
        {
            Owner = opened.Owner;
            UsesBalancePeriods = opened.UsesBalancePeriods;
        });
    }

    /// <summary>Gets the owner established by the opening event.</summary>
    public ActorAttribution? Owner { get; private set; }

    internal bool UsesBalancePeriods { get; private set; }

    /// <summary>Gets the stream for the ownership record.</summary>
    public static EventStreamAddress StreamFor(TenantId tenant, Uuid id) =>
        new(tenant.Value, AccountsPortiaExtensions.StreamArea, id.ToString());

    /// <summary>Records ownership once and returns the original outcome on replay.</summary>
    public Result<PortiaCreateOutcome> Open(ActorAttribution owner, bool canWrite = true)
    {
        ArgumentNullException.ThrowIfNull(owner);

        if (Owner is { } existing)
        {
            return existing == owner
                ? PortiaCreateOutcome.Repeated()
                : RequestError.Conflict("The account has a different owner.");
        }

        if (!canWrite)
            return RequestError.Conflict("Account operations are paused.", isTransient: true);

        RaiseEvent(new AccountOpened(owner) { UsesBalancePeriods = true });
        return PortiaCreateOutcome.Created();
    }
}
