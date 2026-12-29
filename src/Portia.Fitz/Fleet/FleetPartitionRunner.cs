using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Assigns fixed partitions by rendezvous hashing over renewable fleet membership, then acquires each assigned
///     lease.
/// </summary>
/// <param name="leases">Acquires partition leases.</param>
/// <param name="membership">Owns this worker's renewable membership and inventory.</param>
/// <param name="logger">Reports membership and partition failures and assignment changes.</param>
/// <param name="timeProvider">Schedules reconciliation and cancellable retry backoff.</param>
public sealed partial class FleetPartitionRunner(
    IPartitionLeaseCompetitor leases,
    IFleetMembership membership,
    ILogger<FleetPartitionRunner>? logger = null,
    TimeProvider? timeProvider = null)
{
    // Doubling from one second reaches the ceiling well inside this many attempts.
    const int MaximumBackoffAttempt = 16;

    /// <summary>Gets the ceiling a retry delay grows to after repeated failures.</summary>
    public static readonly TimeSpan MaximumRetryBackoff = TimeSpan.FromSeconds(30);

    static readonly TimeSpan InitialRetryBackoff = TimeSpan.FromSeconds(1);

    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    readonly IPartitionLeaseCompetitor _leases = leases ?? throw new ArgumentNullException(nameof(leases));
    readonly ILogger<FleetPartitionRunner>? _logger = logger;
    readonly IFleetMembership _membership = membership ?? throw new ArgumentNullException(nameof(membership));

    /// <summary>
    ///     Runs assigned partitions until cancellation. Every fleet worker must use the same selector, partitions, and
    ///     algorithm.
    /// </summary>
    /// <param name="partitions">The fixed set of exact lease routes outside the membership area.</param>
    /// <param name="onPartitionAcquired">Runs while the partition lease is held.</param>
    /// <param name="options">Membership, timing, and optional stable worker identity.</param>
    /// <param name="ct">Cancels the run.</param>
    /// <returns>The complete lifetime, including observation of all revoked work.</returns>
    public Task RunAsync(
        IReadOnlyCollection<string> partitions,
        Func<string, CancellationToken, Task> onPartitionAcquired,
        FleetRunOptions options,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onPartitionAcquired);
        return RunOwnedAsync(() => partitions, (partition, ownership) => onPartitionAcquired(partition, ownership.Stopping),
            options, ct);
    }

    /// <summary>Reconciles a changing partition snapshot without restarting retained assignments.</summary>
    /// <param name="partitions">Reports the current set of exact lease routes outside the membership area.</param>
    /// <param name="onPartitionAcquired">Runs while the partition lease is held.</param>
    /// <param name="options">Membership, timing, and optional stable worker identity.</param>
    /// <param name="ct">Cancels the run.</param>
    /// <returns>The complete lifetime, including observation of all revoked work.</returns>
    public Task RunAsync(
        Func<IReadOnlyCollection<string>> partitions,
        Func<string, CancellationToken, Task> onPartitionAcquired,
        FleetRunOptions options,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ArgumentNullException.ThrowIfNull(onPartitionAcquired);
        ArgumentNullException.ThrowIfNull(options);
        return RunOwnedAsync(partitions, (partition, ownership) => onPartitionAcquired(partition, ownership.Stopping),
            options, ct);
    }

    /// <summary>Runs partitions whose work also needs to know when its lease was lost instead of released.</summary>
    internal Task RunOwnedAsync(
        Func<IReadOnlyCollection<string>> partitions,
        Func<string, WorkloadOwnership, Task> onPartitionAcquired,
        FleetRunOptions options,
        CancellationToken ct
    )
    {
        options.Validate(partitions());
        return RunMembershipAsync(partitions, onPartitionAcquired,
            options with { WorkerId = options.WorkerId ?? Guid.NewGuid().ToString("D") }, ct);
    }

    async Task RunMembershipAsync(
        Func<IReadOnlyCollection<string>> partitions,
        Func<string, WorkloadOwnership, Task> callback,
        FleetRunOptions options,
        CancellationToken ct
    )
    {
        using var fleet = new FleetRun(options, ct);
        var attempt = 0;
        var held = false;
        Exception? terminal = null;

        while (!fleet.Ending.IsCancellationRequested)
        {
            var session = new MembershipSession();

            try
            {
                await _membership.RunAsync(options, (observer, membershipCt) =>
                        ReconcileAsync(partitions, callback, options, observer, session, fleet, membershipCt), fleet.Ending)
                    .ConfigureAwait(false);
                held = false;

                if (!fleet.Ending.IsCancellationRequested)
                    Fault(RunnerFaultStage.Acquisition);
            }
            catch (OperationCanceledException) when (fleet.Ending.IsCancellationRequested)
            {
                break;
            }
            catch (WorkloadFailureException failure)
            {
                terminal = failure;
                break;
            }
            catch (LeaseException ex) when (ex.DomainCode == FitzErrorCodes.LeaseHeld)
            {
                // An earlier run under this worker ID holds the membership until its lease expires. Report
                // it once: it is normal after a crash, and lasts only when two workers share an ID.
                if (!held)
                    Fault(RunnerFaultStage.Acquisition, ex);
                else if (_logger is not null)
                    LogContention(_logger);

                held = true;
            }
            catch (Exception ex)
            {
                held = false;
                Fault(RunnerFaultStage.Acquisition, ex);
            }

            // A session that saw this worker in a ready inventory made progress, so the next retry
            // starts short again rather than inheriting the backoff an earlier outage had grown.
            attempt = session.WasReady || held ? 1 : NextAttempt(attempt);

            if (!await BackoffAsync(attempt, fleet.Ending).ConfigureAwait(false))
                break;
        }

        // Membership has ended, so peers can already take what has stopped. Each partition that is still
        // stopping keeps its own lease.
        foreach (var stop in fleet.Stops)
        {
            try
            {
                await stop.ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                terminal = Combine(terminal, failure);
            }
        }

        ReportReconciliation(options.WorkerId!, fleet);

        if (terminal is not null)
            ExceptionDispatchInfo.Capture(terminal).Throw();
    }

    async Task ReconcileAsync(
        Func<IReadOnlyCollection<string>> partitions,
        Func<string, WorkloadOwnership, Task> callback,
        FleetRunOptions options,
        ILeaseInventoryObserver observer,
        MembershipSession session,
        FleetRun fleet,
        CancellationToken ct
    )
    {
        var active = new Dictionary<string, PartitionRun>(StringComparer.Ordinal);
        var assignments = new FleetAssignmentCache();
        var prefix = options.MembershipSelector[..^1];
        var memberRoute = prefix + options.WorkerId;
        var unavailable = false;
        var settled = new SettledMembership(options.MembershipSettleIntervals, options.TakeoverGraceIntervals);
        IReadOnlyDictionary<string, LeaseListItem>? observed = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var inventoryReady = observer.IsReady;
                var snapshot = observer.View;
                var workers = WorkersIn(snapshot, prefix);
                var available = inventoryReady && observer.IsReady;

                if (available && session.WasReady && !workers.ContainsKey(options.WorkerId!))
                {
                    // This worker has lost its own membership. Peers may still honor their takeover
                    // grace, but this session must cancel all callbacks and obtain fresh grants.
                    Fault(RunnerFaultStage.Acquisition);
                    break;
                }

                if (!available)
                {
                    settled.Interrupt();
                    observed = null;
                }
                else if (!ReferenceEquals(snapshot, observed))
                {
                    // Every refresh replaces the view. Reading the same one again shows nothing new.
                    settled.Observe(workers);
                    observed = snapshot;
                }

                var ready = available && settled.Workers?.Contains(options.WorkerId!) == true;

                if (!ready && !unavailable && !available)
                {
                    Fault(RunnerFaultStage.Acquisition);
                }

                unavailable = !ready;
                session.WasReady |= ready;
                var current = partitions();
                options.Validate(current);
                // Withdrawn routes must stop even if the inventory is unavailable or a join is settling.
                // Only redistribution of still-desired routes is voluntary and subject to the release cap.
                var desired = current.ToHashSet(StringComparer.Ordinal);
                var assigned = ready
                    ? assignments.GetAssignments(current, settled.Workers!, options.WorkerId!)
                    : active.Keys.Where(desired.Contains).ToHashSet(StringComparer.Ordinal);
                // Work that is still running after its lease was lost has to stop within the same limit.
                var revoked = active.Where(item => !desired.Contains(item.Key) || item.Value.HasLostLease)
                    .Select(static item => item.Key).ToList();

                if (ready)
                {
                    // Hand work only to a worker that is still there. One that has just left keeps its
                    // place until its grace period ends, but cannot take over anything new.
                    var recipients = WorkersIn(observer.View, prefix);

                    if (observer.IsReady)
                    {
                        revoked.AddRange(active.Keys.Where(partition => desired.Contains(partition)
                                && !assigned.Contains(partition) && !active[partition].HasLostLease
                                && assignments.OwnerOf(partition) is { } owner
                                && recipients.ContainsKey(owner) && !settled.HasLeft(owner))
                            .Order(StringComparer.Ordinal).Take(options.MaxVoluntaryReleasesPerReconciliation));
                    }
                }

                Stop(revoked);
                ObserveStopped();

                ct.ThrowIfCancellationRequested();

                var started = 0;

                foreach (var partition in assigned)
                {
                    // A partition assigned back while it is still stopping starts again once it has stopped.
                    if (active.ContainsKey(partition) || fleet.Stopping.ContainsKey(partition))
                        continue;

                    // The rest start on later reconciliations; they stay assigned and unstarted.
                    if (started++ == options.MaxAcquisitionsPerReconciliation)
                        break;

                    ct.ThrowIfCancellationRequested();
                    active.Add(partition, new PartitionRun(
                        run => CompeteAsync(partition, StartGrantedAsync, options.TtlSeconds, fleet, run), CancelAsync, ct));
                    PortiaTelemetry.RecordFleetAssignment(options.WorkerId!, partition, true, _logger);
                }

                foreach (var run in active.Values.Where(run => run.Execution.IsCompleted))
                    await run.Execution.ConfigureAwait(false);

                ReportReconciliation(options.WorkerId!, fleet);
                await Task.Delay(options.ReconciliationInterval, _clock, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Signal every partition now, but do not wait here. The worker leaves the fleet first, so its
            // slowest partition does not keep peers from taking the others.
            Stop([.. active.Keys]);
        }

        void Stop(List<string> revoked)
        {
            if (revoked.Count == 0)
                return;

            var released = revoked.Select(partition => (partition, active[partition])).ToArray();

            foreach (var (partition, run) in released)
            {
                _ = active.Remove(partition);
                fleet.Stopping.Add(partition, run);
            }

            fleet.Stops.Add(StopAsync(released, options.PartitionStopTimeout, fleet));
        }

        void ObserveStopped()
        {
            foreach (var (partition, run) in fleet.Stopping)
            {
                // Work that failed permanently must not start again before its failure ends the runner.
                if (!run.StopAsync().IsCompleted || run.Failure is not null)
                    continue;

                _ = fleet.Stopping.Remove(partition);
                PortiaTelemetry.RecordFleetAssignment(options.WorkerId!, partition, false, _logger);
            }

            _ = fleet.Stops.RemoveAll(static stop => stop.IsCompletedSuccessfully);
        }

        async Task StartGrantedAsync(string partition, WorkloadOwnership ownership)
        {
            var token = ownership.Stopping;

            // The inventory can become unavailable between competition and grant. Keep renewing the
            // shard but admit no new work until membership is visible again. Either loss cancels the wait.
            while (!token.IsCancellationRequested)
            {
                if (observer.IsReady)
                {
                    var included = observer.View.ContainsKey(memberRoute);

                    if (observer.IsReady)
                    {
                        if (included && !token.IsCancellationRequested)
                            await callback(partition, ownership).ConfigureAwait(false);

                        return;
                    }
                }

                await Task.Delay(options.ReconciliationInterval, _clock, token).ConfigureAwait(false);
            }
        }

        static Dictionary<string, LeaseListItem> WorkersIn(
            IReadOnlyDictionary<string, LeaseListItem> view,
            string membershipPrefix
        ) => view.Where(item => item.Key.StartsWith(membershipPrefix, StringComparison.Ordinal)
                && FleetRunOptions.IsSegment(item.Key[membershipPrefix.Length..]))
            .ToDictionary(item => item.Key[membershipPrefix.Length..], item => item.Value, StringComparer.Ordinal);
    }

    // A partition that fails or overruns its limit ends the runner, whatever its membership is doing then.
    async Task StopAsync((string Partition, PartitionRun Run)[] runs, TimeSpan timeout, FleetRun fleet)
    {
        try
        {
            await ObserveAsync(runs, timeout).ConfigureAwait(false);
        }
        catch
        {
            await fleet.EndAsync().ConfigureAwait(false);
            throw;
        }
    }

    // The first failure stays the one reported, except that a workload failure outranks a stop timeout.
    static Exception Combine(Exception? terminal, Exception failure)
    {
        if (terminal is null || ReferenceEquals(terminal, failure))
            return failure;

        if (failure is WorkloadFailureException && terminal is not WorkloadFailureException)
            (terminal, failure) = (failure, terminal);

        ProcessorFailureException.RecordCleanup(terminal, failure);
        return terminal;
    }

    async Task CompeteAsync(
        string partition,
        Func<string, WorkloadOwnership, Task> callback,
        ulong ttl,
        FleetRun fleet,
        PartitionRun run
    )
    {
        var ct = run.Cancellation.Token;
        var acquisitions = fleet.Acquisitions;
        var attempt = 0;
        // Portia owns the retry loop. A server-side queued acquisition can monopolize Fitz's
        // single acquisition lane and prevent the other assigned partitions from competing.
        var execution = new LeaseExecutionOptions();

        while (!ct.IsCancellationRequested)
        {
            var acquired = false;
            var held = false;
            var leaseCallbackCompleted = false;
            var leaseCancellation = CancellationToken.None;
            var granted = 0L;

            try
            {
                await acquisitions.EnterAsync(priority: false, ct).ConfigureAwait(false);

                try
                {
                    ct.ThrowIfCancellationRequested();
                    _ = Interlocked.Increment(ref fleet.Competitions);
                    // Keep the lease scope alive through revocation so it can release
                    // a late grant or keep renewing while admitted work cleans up.
                    await _leases.WithLeaseAsync(partition, ttl, async leaseCt =>
                    {
                        // Keep the coordination connection available for renewals. Only the request
                        // through grant or failure occupies a slot, independent of the lease lifetime.
                        acquired = true;
                        granted = _clock.GetTimestamp();
                        leaseCancellation = leaseCt;
                        _ = Interlocked.Increment(ref fleet.Grants);
                        PortiaTelemetry.RecordFleetLeaseGranted(_logger);
                        acquisitions.Exit();
                        using var work = CancellationTokenSource.CreateLinkedTokenSource(leaseCt, ct);
                        run.Start(leaseCt);

                        try
                        {
                            if (!work.IsCancellationRequested)
                                await callback(partition, new WorkloadOwnership(work.Token, leaseCt)).ConfigureAwait(false);
                        }
                        catch (WorkloadFailureException failure)
                        {
                            // Keep it here: the lease scope can end late, or with its own error instead.
                            run.Failure = failure;
                            throw;
                        }
                        finally
                        {
                            run.Finish();
                        }
                    }, execution, run.LeaseDeadline.Token).ConfigureAwait(false);
                    leaseCallbackCompleted = true;
                }
                finally
                {
                    if (!acquired)
                    {
                        acquisitions.Exit();
                    }
                    else
                    {
                        var lost = leaseCancellation.IsCancellationRequested && !ct.IsCancellationRequested;
                        ref var outcome = ref (lost ? ref fleet.Losses : ref (leaseCallbackCompleted
                            ? ref fleet.Releases : ref fleet.Unconfirmed));
                        _ = Interlocked.Increment(ref outcome);
                        PortiaTelemetry.RecordFleetLeaseEnded(lost, leaseCallbackCompleted, _logger);
                    }
                }
            }
            catch (Exception) when (run.Failure is not null)
            {
                ExceptionDispatchInfo.Capture(run.Failure).Throw();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (LeaseException ex) when (!acquired && ex.DomainCode == FitzErrorCodes.LeaseHeld)
            {
                held = true;

                if (_logger is not null)
                    LogContention(_logger);
            }
            catch (Exception ex)
            {
                Fault(acquired ? RunnerFaultStage.Workload : RunnerFaultStage.Acquisition, ex);
            }

            // Work that ended by itself, or held the lease for a while, made progress, so the next retry
            // starts short again. Work that keeps failing right after its grant sets the whole shard up
            // again each time, so it backs off. A lease held by another worker is a handoff in progress,
            // not an outage, so its retry stays short too.
            var progressed = acquired && (leaseCallbackCompleted || _clock.GetElapsedTime(granted) >= MaximumRetryBackoff);
            attempt = progressed || held ? 1 : NextAttempt(attempt);

            if (!await BackoffAsync(attempt, ct).ConfigureAwait(false))
            {
                break;
            }
        }
    }

    // A flat delay retried the whole fleet in lockstep, so a broker that had just failed was hit
    // again by every worker at once. The delay doubles to a ceiling, and half of it is randomized
    // so recovering workers spread out instead of rebuilding the burst that caused the outage.
    // Past the ceiling the count no longer changes the delay, so it stops growing rather than
    // running to overflow in a process that retries for a very long time.
    static int NextAttempt(int attempt) => attempt >= MaximumBackoffAttempt ? attempt : attempt + 1;

    async Task<bool> BackoffAsync(int attempt, CancellationToken ct)
    {
        // The caller's counter is clamped as it grows, so a runner that retries for long enough to
        // overflow it cannot end up shifting by a negative exponent and computing a negative delay.
        var ceiling = Math.Min(InitialRetryBackoff.Ticks * (1L << (attempt - 1)), MaximumRetryBackoff.Ticks);
        var delay = TimeSpan.FromTicks(ceiling / 2 + Random.Shared.NextInt64(ceiling / 2));

        try
        {
            await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    async Task CancelAsync(CancellationTokenSource cancellation)
    {
        try
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Fault(RunnerFaultStage.Cleanup, ex);
        }
    }

    async Task ObserveAsync((string Partition, PartitionRun Run)[] runs, TimeSpan timeout)
    {
        runs = [.. runs.Where(item => !item.Run.ObservationClaimed)];

        if (runs.Length == 0)
        {
            return;
        }

        (string Partition, PartitionRun Run)[] timedOut = [];

        try
        {
            await Task.WhenAll(runs.Select(item => item.Run.StopAsync())).WaitAsync(timeout, _clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            var pending = runs.Where(item => !item.Run.StopAsync().IsCompleted).ToArray();

            // Only work that is still running is a failure. When the broker has not confirmed a release,
            // the lease expires by itself and nothing runs under it.
            timedOut = [.. pending.Where(item => item.Run.IsWorking)];

            foreach (var (_, run) in pending)
                run.AbortLease(CancelAsync);
        }
        catch (Exception)
        {
            // The complete set has stopped. Observe each task below so callback failures and
            // cleanup remain isolated and reported through the existing runner-fault contract.
        }

        WorkloadFailureException? terminal = null;

        foreach (var (_, run) in runs)
        {
            if (run.TryClaimObservation())
            {
                // The work can already have failed for good while its release or a cancellation callback is stuck.
                var observed = ObserveCompletedAsync(run);

                if (run.StopAsync().IsCompleted)
                    await observed.ConfigureAwait(false);

                var failure = run.Failure;

                if (terminal is null)
                    terminal = failure;
                else if (failure is not null && !ReferenceEquals(terminal, failure))
                    ProcessorFailureException.RecordCleanup(terminal, failure);
            }
        }

        FleetPartitionTerminationTimeoutException? timeoutFailure = null;

        if (timedOut.Length != 0)
        {
            timeoutFailure = new FleetPartitionTerminationTimeoutException(
                [.. timedOut.Select(item => item.Partition)], timeout);
            PortiaTelemetry.RecordRunnerFault(nameof(FleetPartitionRunner), RunnerFaultStage.Cleanup, timeoutFailure);

            if (_logger is not null)
                LogPartitionTerminationTimeout(_logger, timeoutFailure);
        }

        if (terminal is not null)
        {
            if (timeoutFailure is not null)
                ProcessorFailureException.RecordCleanup(terminal, timeoutFailure);

            ExceptionDispatchInfo.Capture(terminal).Throw();
        }

        if (timeoutFailure is not null)
            throw timeoutFailure;
    }

    async Task ObserveCompletedAsync(PartitionRun run)
    {
        try
        {
            await run.StopAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Fault(RunnerFaultStage.Cleanup, ex);
        }
        finally
        {
            await run.LeaseAbort.ConfigureAwait(false);
            run.Registration.Dispose();
            run.Cancellation.Dispose();
            run.LeaseDeadline.Dispose();
        }
    }

    void Fault(RunnerFaultStage stage, Exception? exception = null) =>
        PortiaTelemetry.RecordRunnerFault(nameof(FleetPartitionRunner), stage, exception, _logger);

    void ReportReconciliation(string workerId, FleetRun fleet)
    {
        var competitions = Interlocked.Exchange(ref fleet.Competitions, 0);
        var grants = Interlocked.Exchange(ref fleet.Grants, 0);
        var releases = Interlocked.Exchange(ref fleet.Releases, 0);
        var losses = Interlocked.Exchange(ref fleet.Losses, 0);
        var unconfirmed = Interlocked.Exchange(ref fleet.Unconfirmed, 0);

        if (_logger is not null && (competitions != 0 || grants != 0 || releases != 0 || losses != 0 || unconfirmed != 0))
            LogReconciliation(_logger, workerId, competitions, grants, releases, losses, unconfirmed);
    }

    [LoggerMessage(EventId = 1103, Level = LogLevel.Information,
        Message = "Fleet worker {WorkerId} reconciled: {Competitions} competitions, {Grants} grants, {Releases} releases, {Losses} losses, {Unconfirmed} unconfirmed lease ends")]
    static partial void LogReconciliation(
        ILogger logger,
        string workerId,
        long competitions,
        long grants,
        long releases,
        long losses,
        long unconfirmed
    );

    [LoggerMessage(EventId = 1102, Level = LogLevel.Debug, Message = "Another worker holds the lease")]
    static partial void LogContention(ILogger logger);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Error,
        Message = "Portia FleetPartitionRunner partition termination timed out")]
    static partial void LogPartitionTerminationTimeout(ILogger logger, Exception exception);

    // What one membership session achieved, for the retry policy that follows it.
    sealed class MembershipSession
    {
        public bool WasReady { get; set; }
    }

    // What outlives a membership session: partitions that are still stopping, and the runner's own end.
    sealed class FleetRun(FleetRunOptions options, CancellationToken ct) : IDisposable
    {
        readonly CancellationTokenSource _ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        internal long Competitions;
        internal long Grants;
        internal long Releases;
        internal long Losses;
        internal long Unconfirmed;

        /// <summary>Cancelled when the caller stops the runner or a partition fails for good.</summary>
        internal CancellationToken Ending => _ending.Token;
        internal PassGate Acquisitions { get; } = new(options.MaxConcurrentAcquisitions);
        internal Dictionary<string, PartitionRun> Stopping { get; } = [with(StringComparer.Ordinal)];
        internal List<Task> Stops { get; } = [];
        internal Task EndAsync() => _ending.CancelAsync();
        public void Dispose() => _ending.Dispose();
    }

    sealed class PartitionRun
    {
        readonly Lazy<Task> _signal;
        Task? _stopping;
        CancellationToken _lease;
        volatile bool _running;
        int _observationClaimed;

        public PartitionRun(
            Func<PartitionRun, Task> execute,
            Func<CancellationTokenSource, Task> cancel,
            CancellationToken membership
        )
        {
            // Subscribe before scheduling work. Host shutdown and revocation must join the
            // same cancellation, including callbacks that outlive the workload.
            _signal = new(() => cancel(Cancellation));
            Registration = membership.Register(() => _ = _signal.Value);
            Execution = Task.Run(() => execute(this), CancellationToken.None);
        }

        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationTokenSource LeaseDeadline { get; } = new();
        public Task LeaseAbort { get; private set; } = Task.CompletedTask;
        public Task Execution { get; }
        public CancellationTokenRegistration Registration { get; }
        /// <summary>Gets whether work, or a callback that observes its cancellation, is still running.</summary>
        public bool IsWorking => _running || !_signal.Value.IsCompleted;
        public bool HasLostLease => _running && _lease.IsCancellationRequested;
        /// <summary>Gets the failure that ended this partition's work for good, set before it stops working.</summary>
        public WorkloadFailureException? Failure { get; set; }

        public void Start(CancellationToken lease)
        {
            _lease = lease;
            _running = true;
        }

        public void Finish() => _running = false;
        public Task StopAsync() => _stopping ??= Task.WhenAll(Execution, _signal.Value);
        public void AbortLease(Func<CancellationTokenSource, Task> cancel) => LeaseAbort = cancel(LeaseDeadline);
        public bool ObservationClaimed => Volatile.Read(ref _observationClaimed) != 0;
        public bool TryClaimObservation() => Interlocked.Exchange(ref _observationClaimed, 1) == 0;
    }
}
