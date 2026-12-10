namespace Acme.Accounts.Core.Features.Accounts.Handlers;

/// <summary>Reads one projected account.</summary>
[RequestGroupMember<AccountsPortiaExtensions.AccountRequests>(RequestComponentRole.Handler)]
public sealed class GetAccountHandler(IAccountReadRepository accounts) : IRequestHandler<GetAccount, AccountReadModel>
{
    /// <inheritdoc />
    public ValueTask<Result<AccountReadModel>> HandleAsync(
        IRequestContext<GetAccount> context,
        CancellationToken ct
    ) => accounts.GetAsync(context.Request.Tenant, context.Request.AccountId, ct);
}
