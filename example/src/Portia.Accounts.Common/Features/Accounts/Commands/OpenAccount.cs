namespace Portia.Accounts.Common.Features.Accounts.Commands;

/// <summary>Opens an account for one tenant.</summary>
/// <param name="Tenant">The tenant that owns the account.</param>
/// <param name="AccountId">The stable account identity.</param>
[Discriminator("accounts.open_account", 1)]
public sealed record OpenAccount(TenantId Tenant, Uuid AccountId)
    : IRequest<PortiaCreateOutcome>, IAccountRequest;
