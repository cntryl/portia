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

        var owner = await sender.SendForResultAsync<GetProcessorStatus, ProcessorStatus>(request, new RemoteRequestOptions
        {
            RouteValues = FitzProcessorStatusRoutes.Values(statusNamespace, workload,
                shardCount?.Invoke() ?? FleetRunOptions.DefaultShardCount),
            ActorToken = actorToken
        }, ownerDeadline.Token).ConfigureAwait(false);

        if (owner is RemoteRequestOutcome<ProcessorStatus>.Completed { Result: var result } && result.Error is not
            {
                Kind: RequestErrorKind.Unavailable, IsTransient: true,
                Message: FitzProcessorStatusRoutes.OwnerUnavailableMessage
            })
        {
            return result;
        }

        // The fallback is a read-only status query. No handler outcome is inferred from a transport outcome.
        ct.ThrowIfCancellationRequested();
        var reader = await sender.SendForResultAsync<GetProcessorStatus, ProcessorStatus>(request, new RemoteRequestOptions
        {
            RouteValues = FitzProcessorStatusRoutes.ReaderValues(statusNamespace),
            ActorToken = actorToken
        }, ct).ConfigureAwait(false);

        if (reader is RemoteRequestOutcome<ProcessorStatus>.Completed { Result: var completed })
            return completed;

        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException($"Could not receive processor status for '{processor}'.");
    }
}
