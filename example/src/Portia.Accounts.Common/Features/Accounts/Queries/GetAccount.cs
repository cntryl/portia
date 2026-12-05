using Portia.Accounts.Common.Features.Accounts.Commands;

namespace Portia.Accounts.Common.Features.Accounts.Queries;

/// <summary>Reads one account's projected balance.</summary>
/// <param name="Tenant">The tenant that owns the account.</param>
/// <param name="AccountId">The account identity.</param>
[Discriminator("accounts.get_account", 1)]
public sealed record GetAccount(TenantId Tenant, Uuid AccountId)
    : IRequest<AccountReadModel>, IReadOnlyRequest, IAccountRequest, ICallable;
