using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed partial class FitzBlockNotificationDispatcher(
    FitzOperationalStore store,
    ILeaseClient leases,
    IServiceScopeFactory scopes,
    IReadOnlyCollection<OperationalScope> notificationScopes,
    TimeProvider clock,
    PortiaDependencyStartup? startup = null,
    ILogger<FitzBlockNotificationDispatcher>? logger = null) : BackgroundService
{
    const int MaxConcurrentTargets = 32;
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    static readonly TimeSpan LeaseTtl = TimeSpan.FromSeconds(30);
    static readonly LeaseExecutionOptions LeaseOptions = new() { WaitForAvailability = false };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (startup is not null && !await startup.WaitForAdmissionAsync(stoppingToken).ConfigureAwait(false))
            return;

        var running = new Dictionary<OperationalTarget, Task>();
        var nextTarget = 0;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var (target, task) in running.ToArray())
                {
                    if (!task.IsCompleted)
                        continue;

                    _ = running.Remove(target);
                    await task.ConfigureAwait(false);
                }

                var targets = new List<OperationalTarget>();

                foreach (var scope in notificationScopes)
                    targets.AddRange(await DiscoverAsync(scope, stoppingToken).ConfigureAwait(false));

                // Keep the discovery budget bounded even when a scope contains thousands of idle workloads.
                var startsRemaining = MaxConcurrentTargets - running.Count;

                for (var visited = 0; visited < targets.Count && startsRemaining > 0; visited++)
                {
                    nextTarget %= targets.Count;
                    var target = targets[nextTarget++];

                    if (running.ContainsKey(target))
                        continue;

                    running.Add(target, DispatchAsync(target, stoppingToken));
                    startsRemaining--;
                }

                await Task.Delay(PollInterval, clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(running.Values).ConfigureAwait(false);
        }
    }

    async ValueTask<OperationalTarget[]> DiscoverAsync(OperationalScope scope, CancellationToken ct)
    {
        try
        {
            return await store.ListTargetsAsync(scope, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogDispatchFailure(logger, ex.GetType().Name);

            return [];
        }
    }

    internal async Task DispatchAsync(OperationalTarget target, CancellationToken ct)
    {
        try
        {
            if (!await store.HasDispatchWorkAsync(target, clock.GetUtcNow(), ct).ConfigureAwait(false))
                return;

            await leases.WithLeaseAsync(store.DeliveryLease(target), LeaseTtl, async leaseCt =>
            {
                var claim = await store.ClaimAsync(target, clock.GetUtcNow(), leaseCt)
                    .ConfigureAwait(false);

                if (claim is null)
                    return;

                leaseCt.ThrowIfCancellationRequested();
                DateTimeOffset? failedAt = null;

                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var observer = scope.ServiceProvider.GetRequiredService<IOperationalBlockObserver>();

                    if (claim.Delivery.Clearance is { } clearance)
                        await observer.BlockClearedAsync(claim.Delivery.Notice, clearance, leaseCt).ConfigureAwait(false);
                    else
                        await observer.BlockRecordedAsync(claim.Delivery.Notice, leaseCt).ConfigureAwait(false);
                }
                catch (Exception) when (!leaseCt.IsCancellationRequested)
                {
                    failedAt = clock.GetUtcNow();
                }

                leaseCt.ThrowIfCancellationRequested();
                await SettleAsync(target, claim, failedAt, leaseCt).ConfigureAwait(false);
            }, LeaseOptions, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (LeaseException ex) when (ex.DomainCode == FitzErrorCodes.LeaseHeld)
        {
            // Another replica owns this target's delivery.
        }
        catch (Exception ex)
        {
            if (logger is not null)
                LogDispatchFailure(logger, ex.GetType().Name);
        }
    }

    async Task SettleAsync(
        OperationalTarget target,
        FitzBlockClaim claim,
        DateTimeOffset? failedAt,
        CancellationToken ct
    )
    {
        while (true)
        {
            try
            {
                _ = await store.SettleAsync(target, claim, failedAt, ct).ConfigureAwait(false);
                return;
            }
            catch (ProjectionConcurrencyException) when (!ct.IsCancellationRequested)
            {
                // Workload writes share this resource. Retry the receipt while holding delivery ownership.
            }
            catch (KvException ex) when (!ct.IsCancellationRequested && ex.DomainCode == FitzErrorCodes.KvIsolationConflict)
            {
                // A conflict can also be reported during commit.
            }

            await Task.Delay(PollInterval, clock, ct).ConfigureAwait(false);
        }
    }

    [LoggerMessage(EventId = 2010, Level = LogLevel.Warning,
        Message = "Operational block notification dispatch will retry after {ExceptionType}")]
    static partial void LogDispatchFailure(ILogger logger, string exceptionType);
}
