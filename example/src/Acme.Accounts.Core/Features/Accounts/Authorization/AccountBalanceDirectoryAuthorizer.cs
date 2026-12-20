namespace Acme.Accounts.Core.Features.Accounts.Authorization;

/// <summary>Requires the balance directory role.</summary>
[RequestGroupMember<AccountsPortiaExtensions.BalanceDirectoryRequests>(RequestComponentRole.Authorizer)]
public sealed class AccountBalanceDirectoryAuthorizer : IRequestAuthorizer<ListAccountBalances>
{
    /// <summary>The role that can read the tenant-wide balance directory.</summary>
    public const string Role = "accounts.balance-directory";

    /// <inheritdoc />
    public ValueTask<Result> AuthorizeAsync(IRequestContext<ListAccountBalances> context, CancellationToken ct) =>
        ValueTask.FromResult(context.Actor.IsInRole(Role)
            ? Result.Success
            : RequestError.Forbidden("The actor cannot list balances for this tenant."));
}
