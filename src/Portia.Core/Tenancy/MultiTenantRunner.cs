using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Runs one instance of a per-tenant component for every currently active tenant, starting a new
///     instance as tenants are added and stopping it as they're removed — the tenant control plane.
///     Deliberately decoupled from projector and reactor
///     specifics: a caller supplies what "start" and "stop" mean for one tenant (typically
///     constructing a tenant-scoped <see cref="EventStreamPattern" /> — using the tenant's own id as
///     its realm, the same convention <see cref="TenantId" /> documents — and driving
///     a projector or reactor pass in a loop against it), so this
///     works the same way for any per-tenant component, not just projectors and reactors.
///     This is orthogonal to fleet distribution: fleet decides which worker process runs a given
///     component; this decides which tenants that component runs for, on whichever worker it's
///     already running on. Every worker runs the same code, so the two concerns compose freely.
/// </summary>
public sealed class MultiTenantRunner
{
    static readonly TimeSpan MaximumTenantRestartInterval = TimeSpan.FromSeconds(30);

    readonly TimeProvider _clock;
    readonly ILogger<MultiTenantRunner>? _logger;
    readonly int _maximumConcurrentStarts;
    readonly uint _restartJitterSalt = unchecked((uint)Random.Shared.NextInt64());
    readonly TimeSpan _restartInterval;
    readonly TimeSpan _shutdownGrace;
    readonly ITenantDirectory _tenantDirectory;
    readonly TimeSpan _tenantStopTimeout;

    /// <summary>Creates a runner.</summary>
    /// <param name="tenantDirectory">Reports active tenants and lifecycle changes.</param>
    /// <param name="options">
    ///     Positive recovery, shutdown, and normal-removal durations; defaults to
    ///     <see cref="MultiTenantRunnerOptions" /> defaults.
    /// </param>
    /// <param name="logger">
    ///     Reports a tenant's start callback faulting even when nothing is listening to
    ///     <see cref="PortiaTelemetry.ActivitySource" />. Supply it explicitly, or configure
    ///     Microsoft.Extensions.Logging with at least one provider before resolving the runner through
    ///     DI; a bare <c>ServiceCollection</c> registration does not create or emit logs.
    /// </param>
    /// <param name="timeProvider">Schedules delays and cleanup deadlines.</param>
    public MultiTenantRunner(
        ITenantDirectory tenantDirectory,
        MultiTenantRunnerOptions? options = null,
        ILogger<MultiTenantRunner>? logger = null,
        TimeProvider? timeProvider = null
    )
    {
        _tenantDirectory = tenantDirectory ?? throw new ArgumentNullException(nameof(tenantDirectory));
        options ??= new MultiTenantRunnerOptions();
        _restartInterval = GetPositive(options.RestartInterval, nameof(options.RestartInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MaximumConcurrentStarts, 0);
        _maximumConcurrentStarts = options.MaximumConcurrentStarts;
        _shutdownGrace = GetPositive(options.ShutdownGrace, nameof(options.ShutdownGrace));
        _tenantStopTimeout = GetPositive(options.TenantStopTimeout, nameof(options.TenantStopTimeout));
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    ///     Starts an instance for every currently active tenant, then keeps starting and stopping
    ///     instances as tenants are added and removed, until cancellation is requested. A tenant
    ///     that's already running when an "added" change arrives for it (e.g. it was already picked
    ///     up at startup) is left alone — added is idempotent, not a restart.
    /// </summary>
    /// <param name="onTenantStarted">
    ///     Runs for a tenant once it becomes active. Runs until the
    ///     tenant is removed or the whole run is cancelled — typically a loop driving a runner
    ///     against a tenant-scoped pattern, not a single pass.
    /// </param>
    /// <param name="onTenantStopped">
    ///     Runs once for a tenant after it's removed and its
    ///     <paramref name="onTenantStarted" /> task has been cancelled and observed. Normal removal
    ///     receives the remainder of one per-tenant stop deadline. Host shutdown supplies a fresh
    ///     token with one shared bounded grace interval, so cooperative cleanup can finish without
    ///     allowing any callback to hang shutdown.
    /// </param>
    /// <param name="ct">
    ///     A token that can cancel the operation. Cancels every active tenant's
    ///     <paramref name="onTenantStarted" /> task and stops watching for further changes.
    /// </param>
    /// <returns>A task representing the run.</returns>
    public async Task RunAsync(
        Func<TenantId, CancellationToken, Task> onTenantStarted,
        Func<TenantId, CancellationToken, Task> onTenantStopped,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(onTenantStarted);
        ArgumentNullException.ThrowIfNull(onTenantStopped);

        var active = new ConcurrentDictionary<TenantId, TenantRun>();
        // Keep this gate alive for callbacks that may outlast the bounded shutdown grace.
        var startGate = new SemaphoreSlim(_maximumConcurrentStarts, _maximumConcurrentStarts);
        var resumable = _tenantDirectory as IResumableTenantDirectory;
        ITenantDirectoryCursor? cursor = null;

        try
        {
            if (resumable is not null)
                cursor = await OpenCursorWithRetryAsync(resumable, ct).ConfigureAwait(false);

            // A transient failure from the directory's live watch stream (a network blip in a
            // real implementation) must not permanently end tenant management for the rest of
            // the process — the same resilience QueueRunner/RequestNotificationRunner already have for
            // their own live streams.
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (cursor is not null)
                    {
                        await foreach (var change in cursor.ReadAsync(ct).WithCancellation(ct).ConfigureAwait(false))
                        {
                            await ApplyChangeAsync(change, onTenantStarted, onTenantStopped, active, startGate, ct)
                                .ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        // Snapshot/watch directories have no resumable cursor. Re-reading complete
                        // membership on reconnect closes the gap between separately opened watches.
                        var snapshot = new HashSet<TenantId>();

                        await foreach (var tenantId in _tenantDirectory.GetActiveTenantsAsync(ct).WithCancellation(ct)
                                           .ConfigureAwait(false))
                        {
                            _ = snapshot.Add(tenantId);
                            Start(tenantId, onTenantStarted, active, startGate, ct);
                        }


                        foreach (var tenantId in active.Keys.ToArray())
                        {
                            if (!snapshot.Contains(tenantId))
                            {
                                await StopRemovedTenantAsync(tenantId, onTenantStopped, active, ct)
                                    .ConfigureAwait(false);
                            }
                        }

                        await foreach (var change in _tenantDirectory.WatchAsync(ct).WithCancellation(ct)
                                           .ConfigureAwait(false))
                        {
                            await ApplyChangeAsync(change, onTenantStarted, onTenantStopped, active, startGate, ct)
                                .ConfigureAwait(false);
                        }
                    }

                    // WatchAsync's enumerable ending on its own, without cancellation, is just as
                    // unexpected as it throwing — a healthy watch stream is meant to run for the
                    // life of this call. Reconnect rather than silently stop watching forever,
                    // and still report it: a silently-repeating clean EOF is exactly the kind of
                    // thing that must be visible, not just handled.
                    if (ct.IsCancellationRequested)
                        break;

                    PortiaTelemetry.RecordRunnerFault(nameof(MultiTenantRunner), RunnerFaultStage.Watch, null, _logger);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (TenantStopTimeoutException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    PortiaTelemetry.RecordRunnerFault(nameof(MultiTenantRunner), RunnerFaultStage.Watch, ex, _logger);
                }

                // Reached after either a faulted or a normally-completed watch — always back off
                // before reconnecting. Without this on the normal-completion path, a directory
                // whose watch keeps ending cleanly (rather than throwing) would spin this loop as
                // fast as GetActiveTenantsAsync/WatchAsync allow, with no pause at all.
                try
                {
                    await Task.Delay(_restartInterval, _clock, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            try
            {
                foreach (var (tenantId, run) in active)
                    Cancel(run.Cancellation);

                using var shutdown = new CancellationTokenSource(_shutdownGrace, _clock);

                foreach (var tenantId in active.Keys.ToArray())
                    await StopAsync(tenantId, onTenantStopped, active, false, shutdown.Token).ConfigureAwait(false);
            }
            finally
            {
                if (cursor is not null)
                    await cursor.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Observes tenant membership for callers that do not own a long-lived callback per tenant.</summary>
    internal async Task RunMembershipAsync(
        Action<TenantId> onTenantStarted,
        Action<TenantId> onTenantStopped,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(onTenantStarted);
        ArgumentNullException.ThrowIfNull(onTenantStopped);

        var active = new HashSet<TenantId>();
        TenantLifecycleChange? pendingChange = null;
        var resumable = _tenantDirectory as IResumableTenantDirectory;
        ITenantDirectoryCursor? cursor = null;

        try
        {
            if (resumable is not null)
                cursor = await OpenCursorWithRetryAsync(resumable, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (cursor is not null)
                    {
                        if (pendingChange is { } pending)
                        {
                            Apply(pending);
                            pendingChange = null;
                        }

                        await foreach (var change in cursor.ReadAsync(ct).WithCancellation(ct).ConfigureAwait(false))
                        {
                            try
                            {
                                Apply(change);
                            }
                            catch when (change.Kind is TenantLifecycleChangeKind.Added or TenantLifecycleChangeKind.Removed)
                            {
                                pendingChange = change;
                                throw;
                            }
                        }
                    }
                    else
                    {
                        var snapshot = new HashSet<TenantId>();

                        await foreach (var tenantId in _tenantDirectory.GetActiveTenantsAsync(ct).WithCancellation(ct)
                                           .ConfigureAwait(false))
                        {
                            if (snapshot.Add(tenantId))
                                Apply(new TenantLifecycleChange(TenantLifecycleChangeKind.Added, tenantId));
                        }

                        List<TenantId>? removed = null;

                        foreach (var tenantId in active)
                        {
                            if (!snapshot.Contains(tenantId))
                                (removed ??= []).Add(tenantId);
                        }

                        if (removed is not null)
                        {
                            foreach (var tenantId in removed)
                                Apply(new TenantLifecycleChange(TenantLifecycleChangeKind.Removed, tenantId));
                        }

                        await foreach (var change in _tenantDirectory.WatchAsync(ct).WithCancellation(ct)
                                           .ConfigureAwait(false))
                        {
                            Apply(change);
                        }
                    }

                    if (ct.IsCancellationRequested)
                        break;

                    PortiaTelemetry.RecordRunnerFault(nameof(MultiTenantRunner), RunnerFaultStage.Watch, null, _logger);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    PortiaTelemetry.RecordRunnerFault(nameof(MultiTenantRunner), RunnerFaultStage.Watch, ex, _logger);
                }

                try
                {
                    await Task.Delay(_restartInterval, _clock, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            try
            {
                foreach (var tenantId in active.ToArray())
                {
                    try
                    {
                        onTenantStopped(tenantId);
                        _ = active.Remove(tenantId);
                    }
                    catch (Exception ex)
                    {
                        ReportCleanupFault(ex);
                    }
                }
            }
            finally
            {
                if (cursor is not null)
                    await cursor.DisposeAsync().ConfigureAwait(false);
            }
        }

        void Apply(TenantLifecycleChange change)
        {
            if (change.Kind == TenantLifecycleChangeKind.Added)
            {
                if (!active.Contains(change.TenantId))
                {
                    onTenantStarted(change.TenantId);
                    _ = active.Add(change.TenantId);
                }
            }
            else if (change.Kind == TenantLifecycleChangeKind.Removed)
            {
                if (active.Contains(change.TenantId))
                {
                    onTenantStopped(change.TenantId);
                    _ = active.Remove(change.TenantId);
                }
            }
            else
            {
                throw new InvalidOperationException($"Unrecognized tenant lifecycle change kind '{change.Kind}'.");
            }
        }
    }

    async ValueTask<ITenantDirectoryCursor> OpenCursorWithRetryAsync(
        IResumableTenantDirectory directory,
        CancellationToken ct
    )
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                return await directory.OpenCursorAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                PortiaTelemetry.RecordRunnerFault(nameof(MultiTenantRunner), RunnerFaultStage.Watch, exception,
                    _logger);
                await Task.Delay(_restartInterval, _clock, ct).ConfigureAwait(false);
            }
        }
    }

    async ValueTask ApplyChangeAsync(
        TenantLifecycleChange change,
        Func<TenantId, CancellationToken, Task> onTenantStarted,
        Func<TenantId, CancellationToken, Task> onTenantStopped,
        ConcurrentDictionary<TenantId, TenantRun> active,
        SemaphoreSlim startGate,
        CancellationToken ct
    )
    {
        if (change.Kind == TenantLifecycleChangeKind.Added)
        {
            Start(change.TenantId, onTenantStarted, active, startGate, ct);
        }
        else if (change.Kind == TenantLifecycleChangeKind.Removed)
        {
            await StopRemovedTenantAsync(change.TenantId, onTenantStopped, active, ct).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException($"Unrecognized tenant lifecycle change kind '{change.Kind}'.");
        }
    }

    async ValueTask StopRemovedTenantAsync(
        TenantId tenantId,
        Func<TenantId, CancellationToken, Task> onTenantStopped,
        ConcurrentDictionary<TenantId, TenantRun> active,
        CancellationToken ct
    )
    {
        using var deadline = new CancellationTokenSource(_tenantStopTimeout, _clock);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        await StopAsync(tenantId, onTenantStopped, active, true, budget.Token, deadline.Token, ct)
            .ConfigureAwait(false);
    }

    void Start(
        TenantId tenantId,
        Func<TenantId, CancellationToken, Task> onTenantStarted,
        ConcurrentDictionary<TenantId, TenantRun> active,
        SemaphoreSlim startGate,
        CancellationToken ct
    )
    {
        // RunAsync only ever calls Start/StopAsync sequentially from its own loops — never
        // concurrently with each other — so this reservation-then-fill isn't racing anything;
        // it's just how a TenantRun's Task can reference the same instance's own Cancellation.
        ct.ThrowIfCancellationRequested();

        if (active.ContainsKey(tenantId))
            return;


        var cts = new CancellationTokenSource();
        var registration = ct.Register(() => Cancel(cts));
        var task = Task.Run(() => RunTenantAsync(tenantId, onTenantStarted, startGate, cts.Token), cts.Token);

        active[tenantId] = new TenantRun(cts, task, registration);
    }

    async Task RunTenantAsync(
        TenantId tenantId,
        Func<TenantId, CancellationToken, Task> onTenantStarted,
        SemaphoreSlim startGate,
        CancellationToken ct
    )
    {
        var consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await startGate.WaitAsync(ct).ConfigureAwait(false);
                Task execution;

                try
                {
                    execution = onTenantStarted(tenantId, ct);
                }
                finally
                {
                    _ = startGate.Release();
                }

                await execution.ConfigureAwait(false);

                if (!ct.IsCancellationRequested)
                {
                    consecutiveFailures = 0;
                    PortiaTelemetry.RecordRunnerFault(nameof(MultiTenantRunner), RunnerFaultStage.Workload,
                        logger: _logger);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures = Math.Min(consecutiveFailures + 1, 32);
                PortiaTelemetry.RecordRunnerFault(nameof(MultiTenantRunner), RunnerFaultStage.Workload, ex, _logger);
            }

            try
            {
                await Task.Delay(GetTenantRestartInterval(tenantId, _restartInterval, consecutiveFailures,
                    _restartJitterSalt), _clock, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    static TimeSpan GetPositive(TimeSpan value, string parameterName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, parameterName);
        return value;
    }

    static TimeSpan GetTenantRestartInterval(
        TenantId tenantId,
        TimeSpan interval,
        int consecutiveFailures,
        uint jitterSalt
    )
    {
        var hash = 2166136261u ^ jitterSalt;

        foreach (var character in tenantId.Value)
            hash = unchecked((hash ^ character) * 16777619u);

        var scale = 1L << Math.Min(Math.Max(consecutiveFailures - 1, 0), 30);
        var maximumTicks = Math.Max(interval.Ticks, MaximumTenantRestartInterval.Ticks);
        var scaledTicks = interval.Ticks > maximumTicks / scale
            ? maximumTicks
            : interval.Ticks * scale;
        var spreadTicks = Math.Min(scaledTicks / 2, maximumTicks - scaledTicks);
        var additionalTicks = (long)(spreadTicks * (hash / (double)uint.MaxValue));
        var restartTicks = scaledTicks + additionalTicks;

        return TimeSpan.FromTicks(restartTicks);
    }

    async ValueTask StopAsync(
        TenantId tenantId,
        Func<TenantId, CancellationToken, Task> onTenantStopped,
        ConcurrentDictionary<TenantId, TenantRun> active,
        bool throwOnTimeout,
        CancellationToken stopToken,
        CancellationToken timeoutToken = default,
        CancellationToken hostToken = default
    )
    {
        if (!active.TryGetValue(tenantId, out var run))
            return;

        Cancel(run.Cancellation);

        var timedOut = false;

        try
        {
            await run.Task.WaitAsync(stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // Host shutdown that interrupts a removal leaves the tenant active, so shutdown still
            // observes its workload within the grace interval before running its stop callback.
            if (hostToken.IsCancellationRequested)
                return;

            _ = ObserveLateStopAsync(run.Task);
            timedOut = throwOnTimeout && timeoutToken.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            // Expected — the tenant's own run observed the cancellation it was just given.
        }
        catch (Exception ex)
        {
            ReportCleanupFault(ex);
        }


        _ = active.TryRemove(tenantId, out _);
        run.Registration.Dispose();
        run.Cancellation.Dispose();

        if (timedOut)
            throw new TenantStopTimeoutException(tenantId, _tenantStopTimeout);


        Task? stop = null;

        try
        {
            stop = onTenantStopped(tenantId, stopToken);
            await stop.WaitAsync(stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            if (stop is not null)
                _ = ObserveLateStopAsync(stop);

            if (throwOnTimeout && timeoutToken.IsCancellationRequested && !hostToken.IsCancellationRequested)
                throw new TenantStopTimeoutException(tenantId, _tenantStopTimeout);
        }
        catch (Exception ex)
        {
            ReportCleanupFault(ex);
        }
    }

    async Task ObserveLateStopAsync(Task stop)
    {
        try
        {
            await stop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportCleanupFault(ex);
        }
    }

    void Cancel(CancellationTokenSource cancellation)
    {
        try
        {
            cancellation.Cancel();
        }
        catch (Exception ex)
        {
            ReportCleanupFault(ex);
        }
    }

    void ReportCleanupFault(Exception exception)
    {
        var errors = exception is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [exception];

        foreach (var error in errors)
            PortiaTelemetry.RecordRunnerFault(nameof(MultiTenantRunner), RunnerFaultStage.Cleanup, error, _logger);
    }

    sealed record TenantRun(
        CancellationTokenSource Cancellation,
        Task Task,
        CancellationTokenRegistration Registration);
}
