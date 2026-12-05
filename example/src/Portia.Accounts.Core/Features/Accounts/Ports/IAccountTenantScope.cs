namespace Portia.Accounts.Core.Features.Accounts.Ports;

/// <summary>Identifies tenants served by the account feature's configured projector.</summary>
public interface IAccountTenantScope
{
    /// <summary>Reports whether the account feature serves the tenant.</summary>
    bool Serves(TenantId tenant);
}
