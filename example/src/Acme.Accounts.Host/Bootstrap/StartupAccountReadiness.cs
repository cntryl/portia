using Acme.Accounts.Common.Features.Accounts.Events;
using Acme.Accounts.Core.Features.Accounts.Aggregates;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Acme.Accounts.Host.Bootstrap;

sealed class StartupAccountReadiness(
    IDomainEventReader events,
    AccountProjectionReader accounts,
    TenantId tenant,
    Uuid accountId
) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var stream = Account.StreamFor(tenant, accountId);
        var opening = await events.ReadRecordAsync(stream, 0, cancellationToken).ConfigureAwait(false);

        if (opening?.Event is not AccountOpened opened ||
            !ActorAttribution.TryFromAuthenticatedPrincipal(RequestActor.System, out var owner) || opened.Owner != owner)
        {
            return HealthCheckResult.Unhealthy("The reference account opening is unconfirmed.");
        }

        var balance = await accounts.GetDirectAsync(tenant, accountId, cancellationToken).ConfigureAwait(false);
        return balance.IsSuccess ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("The reference account projection is unconfirmed.");
    }
}
