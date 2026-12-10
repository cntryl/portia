namespace Acme.Accounts.Core.Features.Accounts.Handlers;

/// <summary>Reads the page from the selected balance directory.</summary>
[RequestGroupMember<AccountsPortiaExtensions.BalanceDirectoryRequests>(RequestComponentRole.Handler)]
public sealed class ListAccountBalancesHandler(IAccountBalanceDirectory balances)
    : IRequestHandler<ListAccountBalances, Page<AccountReadModel>>
{
    /// <inheritdoc />
    public ValueTask<Result<Page<AccountReadModel>>> HandleAsync(
        IRequestContext<ListAccountBalances> context,
        CancellationToken ct
    ) => balances.ReadPageAsync(context.Request.Tenant, context.Request.Page, context.Request.MinimumBalanceCents, ct);
}
