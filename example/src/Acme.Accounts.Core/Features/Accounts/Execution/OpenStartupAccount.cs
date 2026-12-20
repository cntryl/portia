namespace Acme.Accounts.Core.Features.Accounts.Execution;

/// <summary>Opens the configured reference account once per tenant when a host starts.</summary>
/// <param name="requests">The request bus that carries the system command.</param>
/// <param name="workload">The workload that identifies the tenant being bootstrapped.</param>
/// <param name="accountId">The account to open.</param>
public sealed class OpenStartupAccount(IRequestBus requests, WorkloadContext workload, Uuid accountId) : IBootstrapHandler
{
    /// <inheritdoc />
    public async ValueTask<Result> HandleAsync(CancellationToken ct)
    {
        var tenant = workload.Tenant ?? throw new InvalidOperationException("Account bootstrap requires a tenant.");
        var result = await requests.SendAsync(new OpenAccount(tenant, accountId), RequestActor.System, ct).ConfigureAwait(false);
        return result.WithoutValue();
    }
}
