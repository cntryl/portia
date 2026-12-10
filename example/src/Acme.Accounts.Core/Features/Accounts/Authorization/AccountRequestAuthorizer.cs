namespace Acme.Accounts.Core.Features.Accounts.Authorization;

/// <summary>
///     Authorizes access to one account within the actor's tenant. Tenant membership itself is decided
///     before this runs by Portia's <see cref="TenantRequestAuthorizer" />.
/// </summary>
[RequestGroupMember<AccountsPortiaExtensions.AccountRequests>(RequestComponentRole.Authorizer)]
public sealed class AccountRequestAuthorizer(IAccountAccess access)
    : IRequestAuthorizer<IAccountRequest>
{
    /// <inheritdoc />
    public ValueTask<Result> AuthorizeAsync(IRequestContext<IAccountRequest> context, CancellationToken ct)
        => ValueTask.FromResult(access.CanAccess(context.Actor, context.Request.AccountId)
            ? Result.Success
            : RequestError.Forbidden("The actor cannot access this account."));
}
