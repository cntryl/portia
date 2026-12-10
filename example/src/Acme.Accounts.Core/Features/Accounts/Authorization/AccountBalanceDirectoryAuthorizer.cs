namespace Acme.Accounts.Core.Features.Accounts.Authorization;

/// <summary>Requires directory access within the configured tenant.</summary>
[RequestGroupMember<AccountsPortiaExtensions.BalanceDirectoryRequests>(RequestComponentRole.Authorizer)]
public sealed class AccountBalanceDirectoryAuthorizer(IAccountTenantScope tenants) : IRequestAuthorizer<ListAccountBalances>
{
    /// <summary>The role that can read the tenant-wide balance directory.</summary>
    public const string Role = "accounts.balance-directory";

    /// <inheritdoc />
    public ValueTask<Result> AuthorizeAsync(IRequestContext<ListAccountBalances> context, CancellationToken ct) =>
        ValueTask.FromResult(context.Actor.IsInRole(Role) && tenants.Serves(context.Request.Tenant)
            ? Result.Success
            : RequestError.Forbidden("The actor cannot list balances for this tenant."));
}
