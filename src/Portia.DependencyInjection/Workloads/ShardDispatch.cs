using System.Runtime.ExceptionServices;

namespace Cntryl.Portia;

// A lease owns the assignments. Only an executing pass uses the shared dispatch gate.
sealed class ShardDispatch(PassGate gate, TimeProvider clock, TimeSpan reconcileInterval, RecentWork? recentWork = null)
{
    const int PriorityBurst = 8;
    const int WakeupCapacity = 256;
    const int DueInterval = 8;

    // Ending a projector can wait for a last save. The ends run one at a time, so their waits add up. They share
    // this much for each membership change and again for the stop, which keeps the total below the time a shard has.
    // A stop during a change leaves the projectors that have not ended yet to the stop, so it never waits for both.
    static readonly TimeSpan SaveTime = TimeSpan.FromSeconds(10);

    // How long one end can keep the next one from starting. Most end at once, and saves then stay one at a time.
    static readonly TimeSpan EndTime = TimeSpan.FromSeconds(2);

    internal sealed record Assignment(Func<bool, CancellationToken, ValueTask<Schedule>> Step, Func<TimeSpan, ValueTask> End)
    {
        /// <summary>Lets a step that has to wait give its dispatch slot back. Null keeps the slot for the whole step.</summary>
        internal DispatchTurn? Turn { get; init; }

        internal Action? ObserveDependencyWait { get; init; }
    }


    internal readonly record struct Schedule(TimeSpan Delay, bool WakeOnCommit = false);

    internal async Task RunAsync(
        Func<WorkloadPartition> snapshot,
        Func<WorkloadIdentity, Action, CancellationToken, Assignment?> create,
        CancellationToken ct,
        Func<WorkloadIdentity, bool>? announced = null
    )
    {
        // Elapsed time, not the wall clock: setting that back must not hold up polling or reconciliation.
        var started = clock.GetTimestamp();
        var wakeups = new ShardWakeups(WakeupCapacity);
        var entries = new Dictionary<WorkloadIdentity, Entry>();
        var delayed = new SortedSet<Entry>(Comparer<Entry>.Create(static (left, right) =>
        {
            var due = left.Due.CompareTo(right.Due);
            return due == 0 ? left.Order.CompareTo(right.Order) : due;
        }));
        var pending = new Queue<WorkloadIdentity>();
        WorkloadPartition? membership = null;
        IEnumerator<WorkloadIdentity>? scan = null;
        var scans = 0L;
        var recent = recentWork?.Open(ct);
        var reconcileAt = TimeSpan.Zero;
        var priority = 0;
        var sweep = false;
        long order = 0;
        Exception? failure = null;
        var active = new Dictionary<Entry, ActivePass>();
        ActivePass? queued = null;
        var saves = new SaveBudget(clock);
        var endTurn = Task.CompletedTask;
        var removed = new Dictionary<Entry, Removal>();
        var lanes = new Dictionary<string, DispatchLane<Entry>>(StringComparer.Ordinal);
        var parked = 0;
        var turns = 0;
        Action pulse = wakeups.Pulse;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var changed = wakeups.ObserveChange();
                var now = clock.GetElapsedTime(started);

                if (now >= reconcileAt)
                {
                    var next = snapshot();
                    reconcileAt = now + reconcileInterval;

                    if (!ReferenceEquals(membership, next))
                    {
                        membership = next;
                        saves = new SaveBudget(clock);
                        StartScan();
                        recent?.Observe(next);

                        foreach (var (identity, entry) in entries)
                        {
                            if (next.Contains(identity) || removed.ContainsKey(entry))
                                continue;

                            if (active.TryGetValue(entry, out var running))
                            {
                                running.Revoke();
                                continue;
                            }

                            EndRemoved(entry, null);
                        }

                        Announce();
                    }
                }

                foreach (var (entry, removal) in removed)
                {
                    if (!removal.End.IsCompleted)
                        continue;

                    // Fails the shard if the cleanup failed, or was cancelled for its own reasons.
                    await removal.End.ConfigureAwait(false);

                    // The stop took over before its turn came.
                    if (!entry.Ended)
                        continue;

                    _ = removed.Remove(entry);
                    _ = entries.Remove(entry.Identity);

                    if (membership!.Contains(entry.Identity))
                    {
                        sweep = true;
                        AnnounceBootstrap(entry.Identity);
                    }
                }

                foreach (var running in active.Values)
                {
                    if (!running.Result.IsCompleted)
                        continue;

                    // The stop ends this one. A failure is still collected here, so that it is reported as it is.
                    if (ct.IsCancellationRequested && !running.Result.IsFaulted)
                        continue;

                    _ = active.Remove(running.Entry);

                    if (running.Revoked)
                    {
                        EndRemoved(running.Entry, running);
                    }
                    else
                    {
                        using (running.Lifetime)
                        {
                            var schedule = await running.Result.ConfigureAwait(false);
                            Park(running.Entry, schedule);
                        }
                    }
                }

                ct.ThrowIfCancellationRequested();

                // Offer at most one extra pass per shard while the worker-wide budget is full.
                if (queued is { Admission.IsCompleted: false })
                {
                    await WaitUntilAsync(changed, reconcileAt).ConfigureAwait(false);
                    continue;
                }

                queued = null;

                // A pass waits for the worker itself, so nothing else here could be admitted either.
                if (active.Keys.FirstOrDefault(static entry => entry.Assignment.Turn is { WorkerFull: true }) is { } full)
                {
                    var turn = full.Assignment.Turn!;
                    turn.WhenNotFull(pulse);

                    try
                    {
                        await WaitUntilAsync(changed, reconcileAt).ConfigureAwait(false);
                    }
                    finally
                    {
                        turn.StopWatchingCapacity(pulse);
                    }

                    continue;
                }

                if (pending.Count == 0)
                {
                    var batch = wakeups.Drain();
                    sweep |= batch.Sweep;

                    foreach (var key in batch.Keys)
                        pending.Enqueue(key);
                }

                if (scan is null && sweep)
                {
                    sweep = false;
                    StartScan();
                }

                if (priority < PriorityBurst && pending.TryDequeue(out var woken))
                {
                    priority++;
                    turns++;

                    if (entries.TryGetValue(woken, out var entry))
                    {
                        if (active.ContainsKey(entry))
                            entry.WokenDuringPass = true;
                        else if (entry.Parked)
                            entry.WokenWhileParked = true;
                        else if (entry.WakeOnCommit)
                            StartPass(entry, true);
                    }

                    continue;
                }

                priority = 0;

                // A scan can be long, and starts over when membership changes. A retry that is due does not wait for it.
                if (turns >= DueInterval && delayed.Min is { } overdue && overdue.Due <= now)
                {
                    turns = 0;
                    StartPass(overdue, false);
                    continue;
                }

                turns++;

                // A processor with new events starts before idle ones. The scan still reaches all the others.
                if ((scan is not null || parked != 0) && recent is not null && recent.TryTake(out var newest))
                {
                    if (!entries.TryGetValue(newest, out var known))
                    {
                        if (membership!.Contains(newest))
                        {
                            StartEntry(newest);
                            continue;
                        }
                    }
                    else if (known.Place is { } place)
                    {
                        lanes[known.Assignment.Turn!.Lane].Promote(place);
                    }
                }

                if (TakeParked() is { } resumed)
                {
                    StartPass(resumed, resumed.WokenWhileParked);
                    continue;
                }

                if (scan is not null && scan.MoveNext())
                {
                    var key = scan.Current;

                    if (!entries.TryGetValue(key, out var entry))
                    {
                        StartEntry(key);
                    }
                    else if (entry.StartedInScan == scans)
                    {
                        // It started ahead of this scan, which has nothing more to do for it.
                    }
                    else if (active.ContainsKey(entry))
                    {
                        entry.WokenDuringPass = true;
                    }
                    else if (entry.Parked)
                    {
                        // It is already waiting for its turn.
                    }
                    else if (entry.WakeOnCommit)
                    {
                        StartPass(entry, false);
                    }

                    continue;
                }

                scan?.Dispose();
                scan = null;

                if (recent is not null && parked == 0)
                    recent.Stop();

                if (delayed.Min is { } due && due.Due <= now)
                {
                    StartPass(due, false);
                    continue;
                }

                if (pending.Count != 0 || sweep)
                    continue;

                var nextRun = delayed.Min is { } first && first.Due < reconcileAt ? first.Due : reconcileAt;

                await WaitUntilAsync(changed, nextRun).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            scan?.Dispose();
            var cleanup = new List<Exception>();

            // Nothing may keep running while the shard waits for an earlier end that is stuck.
            foreach (var running in active.Values)
                running.Revoke();

            // An end that already started keeps its own time. The ones after it are left to the stop.
            foreach (var removal in removed.Values)
            {
                // The stop does not cancel an end, so every failure is its own.
                if (await Record(removal.End).ConfigureAwait(false) is { } ended)
                    Fail(ended);
            }

            foreach (var running in active.Values)
            {
                // It failed by itself, so report that failure as it is.
                if (running.Result.IsFaulted && failure is null)
                    failure = await Record(running.Result).ConfigureAwait(false);
            }

            saves = new SaveBudget(clock);

            foreach (var running in active.Values.Concat(removed.Where(static item => !item.Key.Ended)
                         .Select(static item => item.Value.Running).OfType<ActivePass>()))
            {
                _ = entries.Remove(running.Identity);

                try
                {
                    await EndRevokedPassAsync(running, saves).ConfigureAwait(false);
                }
                catch (Exception exception) when (!ReferenceEquals(exception, failure))
                {
                    cleanup.Add(exception);
                }
                catch
                {
                    // Already the reported failure.
                }
            }

            foreach (var entry in entries.Values.Where(static entry => !entry.Ended))
            {
                try
                {
                    await EndAsync(entry, saves).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    cleanup.Add(exception);
                }
            }

            if (recent is not null)
                await recent.DisposeAsync().ConfigureAwait(false);

            if (cleanup.Count != 0)
            {
                var errors = new AggregateException(cleanup);

                if (failure is null)
                    failure = errors;
                else
                    ProcessorFailureException.RecordCleanup(failure, errors);
            }
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();

        void Fail(Exception exception)
        {
            if (failure is null)
                failure = exception;
            else if (!ReferenceEquals(failure, exception))
                ProcessorFailureException.RecordCleanup(failure, exception);
        }

        static async Task<Exception?> Record(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        // Work the application waits for is visible as outstanding before the scan gets to it.
        void Announce()
        {
            if (announced is null)
                return;

            foreach (var key in membership!.Keys)
                AnnounceBootstrap(key);
        }

        void AnnounceBootstrap(WorkloadIdentity key)
        {
            if (announced?.Invoke(key) != true || entries.ContainsKey(key) ||
                create(key, () => wakeups.Signal(key), ct) is not { } assignment)
            {
                return;
            }

            var entry = new Entry(key, assignment) { StartedInScan = scans };
            entries.Add(key, entry);
            Park(entry, new Schedule(TimeSpan.Zero));
        }

        // Ends run off the driver and in turn. One that is stuck delays the next only for a moment.
        void EndRemoved(Entry entry, ActivePass? running)
        {
            _ = delayed.Remove(entry);
            Unpark(entry);
            entry.WakeOnCommit = false;
            var end = EndRemovedAsync(endTurn, entry, running, saves);
            endTurn = PassTurnAsync(endTurn, end);
            removed.Add(entry, new Removal(running, end));
            _ = end.ContinueWith(static (_, state) => ((ShardWakeups)state!).Pulse(), wakeups,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        // Never fails. The driver observes how each end went.
        async Task PassTurnAsync(Task turn, Task end)
        {
            await turn.ConfigureAwait(false);
            await end.WaitAsync(EndTime, clock, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task EndRemovedAsync(Task turn, Entry entry, ActivePass? running, SaveBudget budget)
        {
            await turn.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

            // The stop ends this one. A failure is still collected here, so that it is reported as it is.
            if (ct.IsCancellationRequested && running?.Result.IsFaulted != true)
                return;

            try
            {
                if (running is null)
                    await EndAsync(entry, budget).ConfigureAwait(false);
                else
                    await EndRevokedPassAsync(running, budget).ConfigureAwait(false);
            }
            finally
            {
                entry.Ended = true;
            }
        }

        void StartScan()
        {
            scan?.Dispose();
            scan = membership!.Keys.GetEnumerator();
            scans++;
        }

        void StartEntry(WorkloadIdentity key)
        {
            if (create(key, () => wakeups.Signal(key), ct) is not { } assignment)
                return;

            var entry = new Entry(key, assignment) { StartedInScan = scans };
            entries.Add(key, entry);
            StartPass(entry, false);
        }

        void StartPass(Entry entry, bool woken)
        {
            _ = delayed.Remove(entry);

            if (entry.Assignment.Turn is { } blocked && IsBlocked(blocked.Lane))
            {
                ParkInLane(entry, blocked.Lane, woken);
                return;
            }

            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task admission;

            try
            {
                admission = gate.EnterAsync(false, lifetime.Token);
            }
            catch
            {
                lifetime.Dispose();
                throw;
            }

            var waiting = !admission.IsCompleted;
            var result = RunPassAsync(entry, woken, admission, waiting, lifetime.Token);
            var running = new ActivePass(entry, lifetime, admission, result);
            active.Add(entry, running);

            if (waiting)
                queued = running;

            _ = result.ContinueWith(static (_, state) => ((ShardWakeups)state!).Pulse(), wakeups,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        async Task<Schedule> RunPassAsync(
            Entry entry,
            bool woken,
            Task admission,
            bool waiting,
            CancellationToken passToken
        )
        {
            await admission.ConfigureAwait(false);

            entry.Assignment.Turn?.Begin(gate, wakeups.Pulse);

            try
            {
                if (waiting)
                    wakeups.Pulse();

                // A synchronous handler must leave its partition driver available to reconcile and revoke it.
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                passToken.ThrowIfCancellationRequested();
                return await entry.Assignment.Step(woken, passToken).ConfigureAwait(false);
            }
            finally
            {
                if (entry.Assignment.Turn is { } turn)
                    turn.End();
                else
                    gate.Exit();
            }
        }

        bool IsBlocked(string lane) =>
            active.Keys.Any(entry => entry.Assignment.Turn is { Waiting: true } turn && turn.Lane == lane);

        void ParkInLane(Entry entry, string name, bool woken)
        {
            if (!lanes.TryGetValue(name, out var lane))
                lanes.Add(name, lane = new DispatchLane<Entry>());

            entry.Place = lane.Add(entry);
            entry.WokenWhileParked = woken;
            parked++;
            entry.Assignment.ObserveDependencyWait?.Invoke();
        }

        void Unpark(Entry entry)
        {
            if (entry.Place is not { } place)
                return;

            DispatchLane<Entry>.Remove(place);
            entry.Place = null;
            parked--;
        }

        Entry? TakeParked()
        {
            if (parked == 0)
                return null;

            foreach (var (name, lane) in lanes)
            {
                if (IsBlocked(name) || lane.Next() is not { } place)
                    continue;

                Unpark(place.Value);
                return place.Value;
            }

            return null;
        }

        void Park(Entry entry, Schedule schedule)
        {
            entry.WakeOnCommit = schedule.WakeOnCommit;

            if (entry.WokenDuringPass && schedule.WakeOnCommit)
                wakeups.Signal(entry.Identity);

            entry.WokenDuringPass = false;

            if (schedule.Delay == Timeout.InfiniteTimeSpan)
                return;

            entry.Due = clock.GetElapsedTime(started) + schedule.Delay;
            entry.Order = ++order;
            _ = delayed.Add(entry);
        }

        async ValueTask WaitUntilAsync(Task signal, TimeSpan deadline)
        {
            var remaining = deadline - clock.GetElapsedTime(started);

            if (remaining <= TimeSpan.Zero)
                return;

            try
            {
                // WaitAsync drops fractions of a millisecond. A wait that ends early finds the deadline
                // still ahead, and spins on immediate timeouts until the clock passes it.
                remaining = TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds));
                await signal.WaitAsync(remaining, clock, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Reconciliation and retry deadlines are checked by the driver.
            }
        }

        async ValueTask EndAsync(Entry entry, SaveBudget budget)
        {
            var left = budget.Begin();

            try
            {
                await entry.Assignment.End(left).ConfigureAwait(false);
            }
            finally
            {
                budget.End();
            }
        }

        async ValueTask EndRevokedPassAsync(ActivePass running, SaveBudget budget)
        {
            using var lifetime = running.Lifetime;
            var completion = Task.WhenAll(running.Cancellation, running.Result);
            Exception? failure = null;

            try
            {
                await completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested && completion.IsCanceled)
            {
            }
            catch (Exception exception)
            {
                failure = running.Result.Exception?.InnerExceptions[0] ?? exception;

                foreach (var secondary in completion.Exception?.InnerExceptions ?? [])
                {
                    if (!ReferenceEquals(failure, secondary))
                        ProcessorFailureException.RecordCleanup(failure, secondary);
                }
            }
            finally
            {
                try
                {
                    await EndAsync(running.Entry, budget).ConfigureAwait(false);
                }
                catch (Exception exception) when (failure is not null)
                {
                    ProcessorFailureException.RecordCleanup(failure, exception);
                }
            }

            if (failure is not null)
                ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    readonly record struct Removal(ActivePass? Running, Task End);

    // A timed-out end can overlap later ones. Charge elapsed cleanup time once, even before the first end returns.
    sealed class SaveBudget(TimeProvider clock)
    {
        readonly Lock _sync = new();
        TimeSpan _left = SaveTime;
        long _started;
        int _active;

        internal TimeSpan Begin()
        {
            lock (_sync)
            {
                if (_active++ == 0)
                {
                    _started = clock.GetTimestamp();
                    return _left;
                }

                return Remaining();
            }
        }

        internal void End()
        {
            lock (_sync)
            {
                if (--_active == 0)
                    _left = Remaining();
            }
        }

        TimeSpan Remaining()
        {
            var left = _left - clock.GetElapsedTime(_started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    sealed class Entry(WorkloadIdentity identity, Assignment assignment)
    {
        bool _ended;
        internal Assignment Assignment { get; } = assignment;
        internal WorkloadIdentity Identity { get; } = identity;
        internal long StartedInScan { get; init; }
        internal TimeSpan Due { get; set; }
        internal long Order { get; set; }
        internal bool WakeOnCommit { get; set; }
        internal bool WokenDuringPass { get; set; }

        // Where the entry waits while its lane is blocked.
        internal LinkedListNode<Entry>? Place { get; set; }
        internal bool Parked => Place is not null;

        // Written by the task that ends the entry.
        internal bool Ended
        {
            get => Volatile.Read(ref _ended);
            set => Volatile.Write(ref _ended, value);
        }
        internal bool WokenWhileParked { get; set; }
    }

    sealed class ActivePass(Entry entry, CancellationTokenSource lifetime, Task admission, Task<Schedule> result)
    {
        Task? _cancellation;
        internal WorkloadIdentity Identity => Entry.Identity;
        internal Entry Entry { get; } = entry;
        internal CancellationTokenSource Lifetime { get; } = lifetime;
        internal Task<Schedule> Result { get; } = result;
        internal Task Admission { get; } = admission;
        internal bool Revoked => _cancellation is not null;
        internal Task Cancellation => _cancellation!;
        internal void Revoke() => _cancellation ??= Lifetime.CancelAsync();
    }
}
