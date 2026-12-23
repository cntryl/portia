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
        options.Validate(partitions);
        var runOptions = options with { WorkerId = options.WorkerId ?? Guid.NewGuid().ToString("D") };
        return RunMembershipAsync(() => partitions, onPartitionAcquired, runOptions, ct);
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
        options.Validate(partitions());
        return RunMembershipAsync(partitions, onPartitionAcquired,
            options with { WorkerId = options.WorkerId ?? Guid.NewGuid().ToString("D") }, ct);
    }

    async Task RunMembershipAsync(
        Func<IReadOnlyCollection<string>> partitions,
        Func<string, CancellationToken, Task> callback,
        FleetRunOptions options,
        CancellationToken ct
    )
    {
        var attempt = 0;
        var acquisitions = new PassGate(options.MaxConcurrentAcquisitions);

        while (!ct.IsCancellationRequested)
        {
            var session = new MembershipSession();

            try
            {
                await _membership.RunAsync(options, (observer, membershipCt) =>
                        ReconcileAsync(partitions, callback, options, observer, session, acquisitions, membershipCt), ct)
                    .ConfigureAwait(false);

                if (!ct.IsCancellationRequested)
                {
                    Fault(RunnerFaultStage.Acquisition);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (WorkloadFailureException)
            {
                throw;
            }
            catch (FleetPartitionTerminationTimeoutException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Fault(RunnerFaultStage.Acquisition, ex);
            }

            // A session that saw this worker in a ready inventory made progress, so the next retry
            // starts short again rather than inheriting the backoff an earlier outage had grown.

            attempt = session.WasReady ? 1 : NextAttempt(attempt);

            if (!await BackoffAsync(attempt, ct).ConfigureAwait(false))
            {
                break;
            }
        }
    }

    async Task ReconcileAsync(
        Func<IReadOnlyCollection<string>> partitions,
        Func<string, CancellationToken, Task> callback,
        FleetRunOptions options,
        ILeaseInventoryObserver observer,
        MembershipSession session,
        PassGate acquisitions,
        CancellationToken ct
    )
    {
        var active = new Dictionary<string, PartitionRun>(StringComparer.Ordinal);
        var assignments = new FleetAssignmentCache();
        var prefix = options.MembershipSelector[..^1];
        var memberRoute = prefix + options.WorkerId;
        var unavailable = false;
        var settled = new SettledMembership(_clock, Intervals(options.MembershipSettleIntervals),
            Intervals(options.TakeoverGraceIntervals));
        // Revoked partitions finish stopping here while reconciliation continues.
        var stopping = new Dictionary<string, PartitionRun>(StringComparer.Ordinal);
        var stops = new List<Task>();
        Exception? terminal = null;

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

                if (available)
                    settled.Observe(workers);
                else
                    settled.Interrupt();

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
                var revoked = active.Keys.Where(partition => !desired.Contains(partition)).ToList();

                if (ready)
                {
                    // Hand work only to a worker that is still there. One that has just left keeps its
                    // place until its grace period ends, but cannot take over anything new.
                    var recipients = WorkersIn(observer.View, prefix);

                    if (observer.IsReady)
                    {
                        revoked.AddRange(active.Keys.Where(partition => desired.Contains(partition)
                                && !assigned.Contains(partition)
                                && assignments.OwnerOf(partition) is { } owner
                                && recipients.ContainsKey(owner) && !settled.HasLeft(owner))
                            .Order(StringComparer.Ordinal).Take(options.MaxVoluntaryReleasesPerReconciliation));
                    }
                }

                if (revoked.Count != 0)
                {
                    var released = revoked.Select(partition => (partition, active[partition])).ToArray();

                    foreach (var (partition, run) in released)
                    {
                        _ = active.Remove(partition);
                        stopping.Add(partition, run);
                    }

                    stops.Add(ObserveAsync(released, options.PartitionStopTimeout));
                }

                await ObserveStoppedAsync().ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();

                var started = 0;

                foreach (var partition in assigned)
                {
                    // A partition assigned back while it is still stopping starts again once it has stopped.
                    if (active.ContainsKey(partition) || stopping.ContainsKey(partition))
                        continue;

                    // The rest start on later reconciliations; they stay assigned and unstarted.
                    if (started++ == options.MaxAcquisitionsPerReconciliation)
                        break;

                    ct.ThrowIfCancellationRequested();
                    active.Add(partition, new PartitionRun(
                        (work, lease) => CompeteAsync(partition, StartGrantedAsync, options.TtlSeconds, acquisitions, session,
                            work, lease),
                        CancelAsync, ct));
                    PortiaTelemetry.RecordFleetAssignment(options.WorkerId!, partition, true, _logger);
                }

                foreach (var run in active.Values.Where(run => run.Execution.IsCompleted))
                    await run.Execution.ConfigureAwait(false);

                ReportReconciliation(options.WorkerId!, session);
                await PauseAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            terminal = ex;
        }

        TimeSpan Intervals(int count) => count == 0 ? TimeSpan.Zero
            : options.ReconciliationInterval.Ticks > TimeSpan.MaxValue.Ticks / count ? TimeSpan.MaxValue
            : options.ReconciliationInterval * count;

        async Task ObserveStoppedAsync()
        {
            foreach (var (partition, run) in stopping)
            {
                // Work that failed permanently must not start again before its failure ends the runner.
                if (!run.StopAsync().IsCompleted || run.Execution.IsFaulted)
                    continue;

                _ = stopping.Remove(partition);
                PortiaTelemetry.RecordFleetAssignment(options.WorkerId!, partition, false, _logger);
            }

            foreach (var stop in stops.Where(static stop => stop.IsCompleted).ToArray())
            {
                _ = stops.Remove(stop);
                await stop.ConfigureAwait(false);
            }
        }

        // A partition that fails or overruns its stop deadline ends the runner without waiting for the interval.
        async Task PauseAsync()
        {
            using var pause = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var interval = Task.Delay(options.ReconciliationInterval, _clock, pause.Token);
            var pending = stops.ToList();

            while (pending.Count != 0 && !interval.IsCompleted)
            {
                var completed = await Task.WhenAny([interval, .. pending]).ConfigureAwait(false);

                if (completed.IsFaulted)
                {
                    await pause.CancelAsync().ConfigureAwait(false);
                    await completed.ConfigureAwait(false);
                }

                _ = pending.Remove(completed);
            }

            await interval.ConfigureAwait(false);
        }

        async Task StartGrantedAsync(string partition, CancellationToken token)
        {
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
                            await callback(partition, token).ConfigureAwait(false);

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

        stops.Add(ObserveAsync([.. active.Select(pair => (pair.Key, pair.Value))], options.PartitionStopTimeout));

        foreach (var stop in stops)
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

        ReportReconciliation(options.WorkerId!, session);

        if (terminal is not null)
            ExceptionDispatchInfo.Capture(terminal).Throw();
    }

    // A workload failure outranks a stop timeout, and both outrank whatever else ended reconciliation.
    static Exception Combine(Exception? terminal, Exception failure)
    {
        if (terminal is not (WorkloadFailureException or FleetPartitionTerminationTimeoutException)
            || ReferenceEquals(terminal, failure))
        {
            return failure;
        }

        if (failure is WorkloadFailureException && terminal is not WorkloadFailureException)
            (terminal, failure) = (failure, terminal);

        ProcessorFailureException.RecordCleanup(terminal, failure);
        return terminal;
    }

    async Task CompeteAsync(
        string partition,
        Func<string, CancellationToken, Task> callback,
        ulong ttl,
        PassGate acquisitions,
        MembershipSession session,
        CancellationToken ct,
        CancellationToken leaseDeadline
    )
    {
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

            try
            {
                await acquisitions.EnterAsync(priority: false, ct).ConfigureAwait(false);

                try
                {
                    ct.ThrowIfCancellationRequested();
                    _ = Interlocked.Increment(ref session.Competitions);
                    // Keep the lease scope alive through revocation so it can release
                    // a late grant or keep renewing while admitted work cleans up.
                    await _leases.WithLeaseAsync(partition, ttl, async leaseCt =>
                    {
                        // Keep the coordination connection available for renewals. Only the request
                        // through grant or failure occupies a slot, independent of the lease lifetime.
                        acquired = true;
                        leaseCancellation = leaseCt;
                        _ = Interlocked.Increment(ref session.Grants);
                        PortiaTelemetry.RecordFleetLeaseGranted(_logger);
                        acquisitions.Exit();
                        using var work = CancellationTokenSource.CreateLinkedTokenSource(leaseCt, ct);

                        if (!work.IsCancellationRequested)
                            await callback(partition, work.Token).ConfigureAwait(false);
                    }, execution, leaseDeadline).ConfigureAwait(false);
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
                        ref var outcome = ref (lost ? ref session.Losses : ref (leaseCallbackCompleted
                            ? ref session.Releases : ref session.Unconfirmed));
                        _ = Interlocked.Increment(ref outcome);
                        PortiaTelemetry.RecordFleetLeaseEnded(lost, leaseCallbackCompleted, _logger);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (WorkloadFailureException)
            {
                throw;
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

            // Holding the lease means the cycle made progress, so the next retry starts short
            // again rather than inheriting the backoff an earlier outage had grown. A lease held by
            // another worker is a handoff in progress, not an outage, so its retry stays short too.

            attempt = acquired || held ? 1 : NextAttempt(attempt);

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
            timedOut = [.. runs.Where(item => !item.Run.StopAsync().IsCompleted)];

            foreach (var (_, run) in timedOut)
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
                WorkloadFailureException? failure;

                if (run.StopAsync().IsCompleted)
                {
                    failure = await ObserveCompletedAsync(run).ConfigureAwait(false);
                }
                else
                {
                    // The workload can already be terminal while one of its cancellation callbacks is stuck.
                    failure = run.Execution.Exception?.InnerException as WorkloadFailureException;
                    _ = ObserveLateAsync(run);
                }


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

    async Task ObserveLateAsync(PartitionRun run) =>
        _ = await ObserveCompletedAsync(run).ConfigureAwait(false);

    async Task<WorkloadFailureException?> ObserveCompletedAsync(PartitionRun run)
    {
        try
        {
            await run.StopAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
        }
        catch (WorkloadFailureException failure)
        {
            Fault(RunnerFaultStage.Cleanup, failure);
            return failure;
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

        return null;
    }

    void Fault(RunnerFaultStage stage, Exception? exception = null) =>
        PortiaTelemetry.RecordRunnerFault(nameof(FleetPartitionRunner), stage, exception, _logger);

    void ReportReconciliation(string workerId, MembershipSession session)
    {
        var competitions = Interlocked.Exchange(ref session.Competitions, 0);
        var grants = Interlocked.Exchange(ref session.Grants, 0);
        var releases = Interlocked.Exchange(ref session.Releases, 0);
        var losses = Interlocked.Exchange(ref session.Losses, 0);
        var unconfirmed = Interlocked.Exchange(ref session.Unconfirmed, 0);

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

    [LoggerMessage(EventId = 1102, Level = LogLevel.Debug, Message = "Another worker holds the partition lease")]
    static partial void LogContention(ILogger logger);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Error,
        Message = "Portia FleetPartitionRunner partition termination timed out")]
    static partial void LogPartitionTerminationTimeout(ILogger logger, Exception exception);

    // What one membership session achieved, for the retry policy that follows it.
    sealed class MembershipSession
    {
        public bool WasReady { get; set; }
        internal long Competitions;
        internal long Grants;
        internal long Releases;
        internal long Losses;
        internal long Unconfirmed;
    }

    sealed class PartitionRun
    {
        readonly Lazy<Task> _signal;
        Task? _stopping;
        int _observationClaimed;

        public PartitionRun(
            Func<CancellationToken, CancellationToken, Task> execute,
            Func<CancellationTokenSource, Task> cancel,
            CancellationToken membership
        )
        {
            // Subscribe before scheduling work. Host shutdown and revocation must join the
            // same cancellation, including callbacks that outlive the workload.
            _signal = new(() => cancel(Cancellation));
            Registration = membership.Register(() => _ = _signal.Value);
            Execution = Task.Run(() => execute(Cancellation.Token, LeaseDeadline.Token), CancellationToken.None);
        }

        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationTokenSource LeaseDeadline { get; } = new();
        public Task LeaseAbort { get; private set; } = Task.CompletedTask;
        public Task Execution { get; }
        public CancellationTokenRegistration Registration { get; }
        public Task StopAsync() => _stopping ??= Task.WhenAll(Execution, _signal.Value);
        public void AbortLease(Func<CancellationTokenSource, Task> cancel) => LeaseAbort = cancel(LeaseDeadline);
        public bool ObservationClaimed => Volatile.Read(ref _observationClaimed) != 0;
        public bool TryClaimObservation() => Interlocked.Exchange(ref _observationClaimed, 1) == 0;
    }
}
