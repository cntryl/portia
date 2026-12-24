using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed class FitzProcessorStatusRpcRegistrar(
    IRpcClient rpc,
    IServiceScopeFactory scopes,
    RequestTransportCatalog catalog,
    Func<string> application,
    ILogger<FitzProcessorStatusRpcRegistrar>? logger = null,
    TimeProvider? timeProvider = null,
    Func<int>? shardCount = null) : IProcessorStatusRpcRegistrar, IAsyncDisposable
{
    // One native endpoint per shard route, shared by the workloads this worker runs in that shard.
    readonly ConcurrentDictionary<(string Application, int Shard), ShardEndpoint> _endpoints = new();
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, RpcWorkerRegistration> _withdrawals = new(StringComparer.Ordinal);
    readonly CancellationTokenSource _cleanupLifetime = new();
    readonly SemaphoreSlim _cleanupWake = new(0, 1);
    readonly Lock _cleanupGate = new();
    Task? _cleanupTask;
    bool _disposed;

    internal FitzProcessorStatusRpcRegistrar(
        FitzApplicationConnection connection,
        IServiceScopeFactory scopes,
        RequestTransportCatalog catalog,
        Func<string> application,
        ILogger<FitzProcessorStatusRpcRegistrar>? logger = null,
        TimeProvider? timeProvider = null,
        Func<int>? shardCount = null
    )
        : this(connection.Client.Rpc, scopes, catalog, application, logger, timeProvider, shardCount)
    {
    }

    public async ValueTask<IAsyncDisposable> RegisterAsync(WorkloadIdentity workload, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workload);
        lock (_cleanupGate)
            ObjectDisposedException.ThrowIf(_disposed, this);
        var statusNamespace = application();
        var shards = shardCount?.Invoke() ?? FleetRunOptions.DefaultShardCount;
        var shard = FitzWorkloadShards.Shard(workload, shards);
        var endpoint = _endpoints.GetOrAdd((statusNamespace, shard),
            static (key, state) => new ShardEndpoint(FitzProcessorStatusRoutes.Route(key.Application, key.Shard),
                key.Application, state.shards, state.Owner.LeaveAsync), (shards, Owner: this));
        var route = endpoint.Route;
        var owned = new FitzProcessorStatusRpcRegistration(workload, endpoint, ct);
        await endpoint.Gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            endpoint.Join(owned);

            if (endpoint.Native is null)
            {
                // A previous owner may have revoked local dispatch while native withdrawal failed.
                // Retry that exact handle before registering the same pattern on this connection.
                if (_withdrawals.TryGetValue(route, out var pending))
                {
                    await pending.UnregisterAsync(ct).ConfigureAwait(false);
                    _ = _withdrawals.TryRemove(new KeyValuePair<string, RpcWorkerRegistration>(route, pending));
                }

                endpoint.Native = await new FitzRpcRequestServer(rpc, scopes, catalog, maxConcurrency: 1)
                    .RegisterAsync<GetProcessorStatus, ProcessorStatus>(route, endpoint.Reject, ct).ConfigureAwait(false);
            }

            return owned;
        }
        catch
        {
            endpoint.Leave(owned);
            owned.Revoke();
            throw;
        }
        finally
        {
            _ = endpoint.Gate.Release();
        }
    }

    // The last workload leaving a shard withdraws its native endpoint, through the same retried
    // withdrawal as before so a failed unregister cannot leave the pattern registered.
    async ValueTask LeaveAsync(ShardEndpoint endpoint, FitzProcessorStatusRpcRegistration owned)
    {
        await endpoint.Gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        RpcWorkerRegistration? native = null;

        try
        {
            if (endpoint.Leave(owned) && endpoint.Native is { } registered)
            {
                native = registered;
                endpoint.Native = null;
            }
        }
        finally
        {
            _ = endpoint.Gate.Release();
        }

        if (native is not null)
            await WithdrawAsync(endpoint.Route, native).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Task cleanup;
        lock (_cleanupGate)
        {
            if (_disposed)
                return;

            _disposed = true;
            cleanup = _cleanupTask ?? Task.CompletedTask;
        }

        await _cleanupLifetime.CancelAsync().ConfigureAwait(false);
        await cleanup.ConfigureAwait(false);
        using var finalWithdrawalBudget = new CancellationTokenSource(TimeSpan.FromSeconds(5), _clock);

        foreach (var pending in _withdrawals.ToArray())
        {
            if (finalWithdrawalBudget.IsCancellationRequested)
                break;

            _ = await TryWithdrawAsync(pending.Key, pending.Value, finalWithdrawalBudget.Token).ConfigureAwait(false);
        }


        _cleanupWake.Dispose();
        _cleanupLifetime.Dispose();
    }

    async ValueTask WithdrawAsync(string route, RpcWorkerRegistration registration)
    {
        _withdrawals[route] = registration;

        if (await TryWithdrawAsync(route, registration, CancellationToken.None).ConfigureAwait(false))
            return;

        lock (_cleanupGate)
        {
            if (_disposed)
                return;

            _cleanupTask ??= CleanupPendingAsync(_cleanupLifetime.Token);

            if (_cleanupWake.CurrentCount == 0)
                _ = _cleanupWake.Release();
        }
    }

    async Task CleanupPendingAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _cleanupWake.WaitAsync(ct).ConfigureAwait(false);
                var delay = TimeSpan.FromSeconds(1);

                while (!_withdrawals.IsEmpty)
                {
                    await Task.Delay(delay, _clock, ct).ConfigureAwait(false);

                    foreach (var pending in _withdrawals.ToArray())
                    {
                        ct.ThrowIfCancellationRequested();
                        _ = await TryWithdrawAsync(pending.Key, pending.Value, ct).ConfigureAwait(false);
                    }


                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    async ValueTask<bool> TryWithdrawAsync(string route, RpcWorkerRegistration registration, CancellationToken ct)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _clock);
            using var cleanupDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            await registration.UnregisterAsync(cleanupDeadline.Token).ConfigureAwait(false);
            _ = _withdrawals.TryRemove(new KeyValuePair<string, RpcWorkerRegistration>(route, registration));
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            // Keep the retryable handle. Native DisposeAsync deliberately swallows failures,
            // which would otherwise leave this pattern registered with no recovery path.
            PortiaTelemetry.RecordRunnerFault(nameof(FitzProcessorStatusRpcRegistrar), RunnerFaultStage.Cleanup,
                exception, logger);
            return false;
        }
    }
}

sealed class FitzProcessorStatusRpcRegistration(
    WorkloadIdentity workload,
    ShardEndpoint endpoint,
    CancellationToken ownership) : IAsyncDisposable
{
    int _active = 1;

    internal bool Accepts(GetProcessorStatus request) =>
        Volatile.Read(ref _active) != 0 && !ownership.IsCancellationRequested
                                        && string.Equals(request.Processor, workload.Name, StringComparison.Ordinal)
                                        && string.Equals(request.Tenant, workload.Tenant?.Value,
                                            StringComparison.Ordinal);

    internal void Revoke() => _ = Interlocked.Exchange(ref _active, 0);

    // Revoke local dispatch before native withdrawal so a retained subscription cannot answer
    // for an owner that has released the workload.
    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _active, 0) == 0 ? ValueTask.CompletedTask : endpoint.ReleaseAsync(this);
}

/// <summary>The shared native endpoint of one shard and the local workloads it answers for.</summary>
sealed class ShardEndpoint(
    string route, string application, int shardCount,
    Func<ShardEndpoint, FitzProcessorStatusRpcRegistration, ValueTask> release)
{
    readonly Lock _members = new();
    HashSet<FitzProcessorStatusRpcRegistration> _active = [];

    internal int MemberCapacity
    {
        get
        {
            lock (_members)
                return _active.Capacity;
        }
    }

    internal string Route { get; } = route;
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal RpcWorkerRegistration? Native { get; set; }

    internal RequestError? Reject(GetProcessorStatus request, string received)
    {
        if (received != Route)
            return FitzRpcRequestServer.UnexpectedRequestContract;

        lock (_members)
        {
            foreach (var member in _active)
            {
                if (member.Accepts(request))
                    return null;
            }
        }

        if (string.IsNullOrWhiteSpace(request.Processor) || !IdentityText.IsValid(request.Processor))
            return FitzRpcRequestServer.UnexpectedRequestContract;

        TenantId? tenant = null;

        if (request.Tenant is { } value)
        {
            if (!TenantId.TryParse(value, null, out var parsed))
                return FitzRpcRequestServer.UnexpectedRequestContract;

            tenant = parsed;
        }

        var workload = new WorkloadIdentity(request.Processor, tenant);
        return FitzProcessorStatusRoutes.Route(application, workload, shardCount) == Route
            ? RequestError.Unavailable(FitzProcessorStatusRoutes.OwnerUnavailableMessage)
            : FitzRpcRequestServer.UnexpectedRequestContract;
    }

    internal ValueTask ReleaseAsync(FitzProcessorStatusRpcRegistration member) => release(this, member);

    internal void Join(FitzProcessorStatusRpcRegistration member)
    {
        lock (_members)
            _ = _active.Add(member);
    }

    /// <summary>Removes a member and reports whether the endpoint has none left.</summary>
    internal bool Leave(FitzProcessorStatusRpcRegistration member)
    {
        lock (_members)
        {
            _ = _active.Remove(member);

            if (_active.Count != 0)
                return false;

            // The endpoint can be reused after ownership moves. Drop the old shard's storage.
            _active = [];
            return true;
        }
    }
}
