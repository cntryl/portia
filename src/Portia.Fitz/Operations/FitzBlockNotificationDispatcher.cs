using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed partial class FitzBlockNotificationDispatcher(
    FitzOperationalStore store,
    IPartitionLeaseCompetitor leases,
    IServiceScopeFactory scopes,
    IReadOnlyCollection<OperationalScope> notificationScopes,
    TimeProvider clock,
    PortiaDependencyStartup? startup = null,
    ILogger<FitzBlockNotificationDispatcher>? logger = null,
    WorkerAdmission? admission = null) : BackgroundService
{
    const int MaxConcurrentTargets = 32;
    const int DiscoveryPageSize = FitzOperationalStore.MaxTargetPageSize;
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    static readonly TimeSpan LeaseTtl = TimeSpan.FromSeconds(30);
    static readonly LeaseExecutionOptions LeaseOptions = new() { WaitForAvailability = false };

    readonly OperationalScope[] _notificationScopes = [.. notificationScopes];
    readonly WorkerAdmission? _admission = admission;
    readonly Dictionary<OperationalScope, DiscoveryProgress> _discovery = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (startup is not null && !await startup.WaitForAdmissionAsync(stoppingToken).ConfigureAwait(false))
            return;

        var running = new Dictionary<OperationalTarget, Task>();
        var nextScope = 0;
        var maximumTargets = Math.Min(MaxConcurrentTargets, _admission?.Maximum ?? MaxConcurrentTargets);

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

                var startsRemaining = maximumTargets - running.Count;

                for (var visited = 0; visited < _notificationScopes.Length && startsRemaining > 0; visited++)
                {
                    var index = (nextScope + visited) % _notificationScopes.Length;
                    var scope = _notificationScopes[index];

                    if (!_discovery.TryGetValue(scope, out var progress))
                        _discovery.Add(scope, progress = new DiscoveryProgress());

                    var page = await DiscoverAsync(scope, progress.Cursor, DiscoveryPageSize, stoppingToken)
                        .ConfigureAwait(false);

                    progress.ObserveCount(page.IndexCount);
                    var processed = 0;

                    foreach (var entry in page.Targets)
                    {
                        if (startsRemaining == 0)
                            break;

                        progress.Cursor = entry.Cursor;
                        progress.Scanned++;
                        processed++;

                        if (running.ContainsKey(entry.Target))
                            continue;

                        running.Add(entry.Target, DispatchAsync(entry.Target, stoppingToken));
                        startsRemaining--;
                    }

                    if (!page.HasMore && processed == page.Targets.Length)
                    {
                        if (progress.Scanned != page.IndexCount)
                        {
                            if (!progress.CountChanged)
                                throw new InvalidDataException("The Fitz operational index page count does not match its head.");
                        }

                        progress.Reset();
                    }
                }

                if (_notificationScopes.Length > 0)
                    nextScope = (nextScope + 1) % _notificationScopes.Length;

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

    async ValueTask<FitzOperationalStore.OperationalTargetPage> DiscoverAsync(
        OperationalScope scope,
        string? after,
        int pageSize,
        CancellationToken ct
    )
    {
        WorkerAdmission.Permit? permit = null;

        try
        {
            if (_admission is { } workerAdmission)
            {
                permit = await workerAdmission.EnterAsync([WorkerAdmission.Operations], false, ct)
                    .ConfigureAwait(false);
            }

            var page = await store.ListTargetPageAsync(scope, after, pageSize, ct).ConfigureAwait(false);
            permit?.Succeed();
            return page;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new FitzOperationalStore.OperationalTargetPage([], 0, false);
        }
        catch (Exception ex)
        {
            permit?.Fail(ex);

            if (logger is not null)
                LogDispatchFailure(logger, ex.GetType().Name);

            return new FitzOperationalStore.OperationalTargetPage([], 0, false);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    sealed class DiscoveryProgress
    {
        internal bool Initialized;
        internal string? Cursor;
        internal int IndexCount;
        internal int Scanned;
        internal bool CountChanged;

        internal void ObserveCount(int count)
        {
            if (Initialized && IndexCount != count)
                CountChanged = true;

            IndexCount = count;
            Initialized = true;
        }

        internal void Reset()
        {
            Initialized = false;
            Cursor = null;
            IndexCount = 0;
            Scanned = 0;
            CountChanged = false;
        }
    }

    internal async Task DispatchAsync(OperationalTarget target, CancellationToken ct)
    {
        WorkerAdmission.Permit? permit = null;

        try
        {
            if (_admission is { } workerAdmission)
            {
                permit = await workerAdmission.EnterAsync([WorkerAdmission.Operations], false, ct)
                    .ConfigureAwait(false);
            }

            if (!await store.HasDispatchWorkAsync(target, clock.GetUtcNow(), ct).ConfigureAwait(false))
            {
                return;
            }

            await leases.WithLeaseAsync(store.DeliveryLease(target), (ulong)LeaseTtl.TotalSeconds, async leaseCt =>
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
            permit?.Succeed();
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
            permit?.Fail(ex);

            if (logger is not null)
                LogDispatchFailure(logger, ex.GetType().Name);
        }
        finally
        {
            permit?.Dispose();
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
