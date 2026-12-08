namespace Acme.Accounts.Common.Features.Accounts.Queries;

/// <summary>Lists projected account balances within the authorized tenant.</summary>
/// <param name="Tenant">The tenant whose balances are requested.</param>
/// <param name="Page">The continuation and page size.</param>
/// <param name="MinimumBalanceCents">An optional nonnegative balance threshold in cents.</param>
[Discriminator("accounts.list_balances", 1)]
public sealed record ListAccountBalances(
    TenantId Tenant,
    PageRequest Page,
    [property: DecimalStringRange("0")] DecimalString? MinimumBalanceCents = null
) : IRequest<Page<AccountReadModel>>, IReadOnlyRequest, ITenantRequest, ICallable;
