using Acme.Accounts.Common.Features.Transactions.Commands;

namespace Acme.Accounts.Core.Features.Transactions.Authorization;

sealed class SettlePostingAuthorizer(IAccountTenantScope tenants) : IRequestAuthorizer<IPostingReconciliationRequest>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<IPostingReconciliationRequest> context, CancellationToken ct) =>
        ValueTask.FromResult(RequestActor.IsSystem(context.Actor) && tenants.Serves(context.Request.Tenant)
            ? Result.Success
            : RequestError.Forbidden("Only the system can reconcile a posting for the configured tenant."));
}
