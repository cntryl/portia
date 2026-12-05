namespace Portia.Accounts.Common.Features.Accounts.Commands;

/// <summary>Shared account identity carried by account commands and queries.</summary>
public interface IAccountRequest : ITenantRequest
{
    /// <summary>Gets the account identity.</summary>
    Uuid AccountId { get; }
}
