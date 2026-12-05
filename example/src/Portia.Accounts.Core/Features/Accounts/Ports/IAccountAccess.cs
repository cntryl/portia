namespace Portia.Accounts.Core.Features.Accounts.Ports;

/// <summary>Account-level authorization supplied by the host's authenticated principal.</summary>
public interface IAccountAccess
{
    /// <summary>Determines whether the principal may access the account.</summary>
    bool CanAccess(ClaimsPrincipal actor, Uuid accountId);
}
