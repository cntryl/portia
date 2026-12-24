using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed class FitzProcessorStatusReader(
    FitzApplicationConnection connection,
    IServiceScopeFactory scopes,
    RequestTransportCatalog catalog,
    Func<string> application,
    ILogger<FitzProcessorStatusReader>? logger,
    TimeProvider clock,
    PortiaDependencyStartup startup) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (await startup.WaitForAdmissionAsync(stoppingToken).ConfigureAwait(false))
        {
            await FitzApplicationWorkers.RetryAsync(nameof(FitzProcessorStatusReader), ServeAsync, TimeSpan.FromSeconds(1),
                clock, logger, stoppingToken).ConfigureAwait(false);
        }
    }

    async Task ServeAsync(CancellationToken ct)
    {
        var route = FitzProcessorStatusRoutes.ReaderRoute(application());
        await using var reader = await new FitzRpcRequestServer(connection.Client.Rpc, scopes, catalog, maxConcurrency: 1)
            .RegisterAsync<GetProcessorStatus, ProcessorStatus>(route,
                (_, received) => !ct.IsCancellationRequested && received == route
                    ? null
                    : FitzRpcRequestServer.UnexpectedRequestContract, ct).ConfigureAwait(false);
        await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
    }
}

sealed class FitzProcessorOwnerProbe(ILeaseClient leases, FleetRunOptions? fleet, TimeProvider clock)
    : IProcessorOwnerProbe
{
    public async ValueTask<ProcessorOwnerStatus> ObserveAsync(WorkloadIdentity identity, CancellationToken ct)
    {
        if (fleet is null)
            return new ProcessorOwnerStatus(null, clock.GetUtcNow(), "unavailable");

        // Workloads are owned through their shard's lease.
        var lease = await leases.QueryAsync(FitzWorkloadShards.Route(fleet, identity), ct)
            .ConfigureAwait(false);
        return new ProcessorOwnerStatus(lease.IsHeld, clock.GetUtcNow(), "fitz_lease");
    }
}
