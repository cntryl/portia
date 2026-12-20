namespace Acme.Accounts.Core.Features.Accounts.Execution;

/// <summary>
///     Authorizes account access using the account grant on the authenticated principal. Tenant membership is
///     Portia's <see cref="TenantRequestAuthorizer" />'s decision, made before this runs.
/// </summary>
public sealed class ClaimAccountAccess : IAccountAccess
{
    /// <inheritdoc />
    public bool CanAccess(RequestActorView actor, Uuid accountId) =>
        RequestActor.IsSystem(actor) || actor.HasClaim("account_id", accountId.ToString());
}
