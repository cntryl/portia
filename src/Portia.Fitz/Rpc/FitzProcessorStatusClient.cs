namespace Cntryl.Portia;

sealed class FitzProcessorStatusClient(
    IRemoteRequestSender sender,
    Func<string> application,
    TimeProvider? clock = null,
    Func<int>? shardCount = null) : IProcessorStatusClient
{
    public async ValueTask<Result<ProcessorStatus>> GetAsync(
        string processor,
        TenantId? tenant = null,
        string? actorToken = null,
        CancellationToken ct = default
    )
    {
        var workload = new WorkloadIdentity(processor, tenant);
        var request = new GetProcessorStatus(processor, tenant?.Value);
        var statusNamespace = application();
        using var timeout = new CancellationTokenSource(ProcessorStatusTimeouts.OwnerResponse,
            clock ?? TimeProvider.System);
        using var ownerDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            var result = await sender.SendAsync<GetProcessorStatus, ProcessorStatus>(request,
                FitzProcessorStatusRoutes.Values(statusNamespace, workload,
                    shardCount?.Invoke() ?? FleetRunOptions.DefaultShardCount), actorToken, ownerDeadline.Token)
                .ConfigureAwait(false);

            if (result.Error is not
                {
                    Kind: RequestErrorKind.Unavailable, IsTransient: true,
                    Message: FitzProcessorStatusRoutes.OwnerUnavailableMessage
                })
            {
                return result;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
        }
        catch (RpcException exception) when (!ct.IsCancellationRequested && exception.DomainCode is
            FitzErrorCodes.RpcWorkerNotFound or FitzErrorCodes.RpcRouteNotRegistered or
            FitzErrorCodes.RpcBackpressure or FitzErrorCodes.RpcTimeout)
        {
        }


        ct.ThrowIfCancellationRequested();
        return await sender.SendAsync<GetProcessorStatus, ProcessorStatus>(request,
            FitzProcessorStatusRoutes.ReaderValues(statusNamespace), actorToken, ct).ConfigureAwait(false);
    }
}
