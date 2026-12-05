namespace Portia.Accounts.Host.Bootstrap;

sealed class OpenStartupAccount(IRequestBus requests, WorkloadContext workload, Uuid accountId) : IBootstrapHandler
{
    public ValueTask<Result> HandleAsync(CancellationToken ct)
    {
        var tenant = workload.Tenant ?? throw new InvalidOperationException("Account bootstrap requires a tenant.");
        IUnaryRequest request = new OpenAccount(tenant, accountId);
        return requests.SendAsync(request, RequestActor.System, ct);
    }
}
