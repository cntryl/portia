namespace Portia.Accounts.Core.Features.Accounts.Ports;

/// <summary>Account operational switch for new writes.</summary>
public interface IAccountOperations
{
    /// <summary>Reports whether account operations are currently available for the tenant.</summary>
    bool IsAvailable(TenantId tenant);
}
