namespace Acme.Accounts.Core.Features.Accounts.Execution;

/// <summary>Rejects requests for tenants the configured account projector does not serve.</summary>
[RequestGroupMember<AccountsPortiaExtensions.AccountRequests>(RequestComponentRole.Guard)]
public sealed class AccountTenantGuard(IAccountTenantScope tenants)
    : IRequestGuard<IAccountRequest>
{
    /// <inheritdoc />
    public ValueTask<Result> GuardAsync(IRequestContext<IAccountRequest> context, CancellationToken ct)
        => ValueTask.FromResult(tenants.Serves(context.Request.Tenant)
            ? Result.Success
            : RequestError.Validation("The account feature is not configured for this tenant."));
}
