using System.Runtime.ExceptionServices;

namespace Cntryl.Portia;

// A lease owns the assignments. Only an executing pass uses the shared dispatch gate.
sealed class ShardDispatch(PassGate gate, TimeProvider clock, TimeSpan reconcileInterval, RecentWork? recentWork = null)
{
    const int PriorityBurst = 8;
    const int WakeupCapacity = 256;

    // Ending a projector can wait for a last save. The ends run one at a time, so their waits add up. They share
    // this much for each membership change and again for the stop, which keeps the total below the time a shard has.
    // A stop during a change leaves the projectors that have not ended yet to the stop, so it never waits for both.
    static readonly TimeSpan SaveTime = TimeSpan.FromSeconds(10);

    internal sealed record Assignment(Func<bool, CancellationToken, ValueTask<Schedule>> Step, Func<TimeSpan, ValueTask> End);
    internal readonly record struct Schedule(TimeSpan Delay, bool WakeOnCommit = false);

    internal async Task RunAsync(
        Func<WorkloadPartition> snapshot,
        Func<WorkloadIdentity, Action, CancellationToken, Assignment?> create,
        CancellationToken ct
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
        var saveTime = SaveTime;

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
                        saveTime = SaveTime;
                        StartScan();
                        recent?.Observe(next);

                        foreach (var (identity, entry) in entries)
                        {
                            if (next.Contains(identity))
                                continue;

                            if (active.TryGetValue(entry, out var running))
                            {
                                running.Revoke();
                                continue;
                            }

                            if (ct.IsCancellationRequested)
                                break;

                            _ = delayed.Remove(entry);
                            _ = entries.Remove(identity);
                            await EndAsync(entry).ConfigureAwait(false);
                        }
                    }
                }

                foreach (var running in active.Values)
                {
                    if (!running.Result.IsCompleted)
                        continue;

                    // The stop ends this one. A failure is still collected here, so that it is reported as it is.
                    if (running.Revoked && ct.IsCancellationRequested && !running.Result.IsFaulted)
                        continue;

                    _ = active.Remove(running.Entry);

                    if (running.Revoked)
                    {
                        _ = entries.Remove(running.Identity);
                        await EndRevokedPassAsync(running).ConfigureAwait(false);

                        if (membership!.Contains(running.Identity))
                            sweep = true;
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

                    if (entries.TryGetValue(woken, out var entry))
                    {
                        if (active.ContainsKey(entry))
                            entry.WokenDuringPass = true;
                        else if (entry.WakeOnCommit)
                            StartPass(entry, true);
                    }

                    continue;
                }

                priority = 0;

                // A processor with new events starts before idle ones. The scan still reaches all the others.
                if (scan is not null && recent is not null && recent.TryTake(out var newest))
                {
                    if (!entries.ContainsKey(newest) && membership!.Contains(newest))
                        StartEntry(newest);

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
                    else if (entry.WakeOnCommit)
                    {
                        StartPass(entry, false);
                    }

                    continue;
                }

                if (scan is not null)
                {
                    scan.Dispose();
                    scan = null;

                    if (recent is not null)
                        await recent.StopAsync().ConfigureAwait(false);
                }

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
            saveTime = SaveTime;
            var cleanup = new List<Exception>();

            foreach (var running in active.Values)
                running.Revoke();

            foreach (var running in active.Values)
            {
                _ = entries.Remove(running.Identity);

                try
                {
                    await EndRevokedPassAsync(running).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    cleanup.Add(exception);
                }
            }

            foreach (var entry in entries.Values)
            {
                try
                {
                    await EndAsync(entry).ConfigureAwait(false);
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
                gate.Exit();
            }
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

        async ValueTask EndAsync(Entry entry)
        {
            var from = clock.GetTimestamp();

            try
            {
                await entry.Assignment.End(saveTime).ConfigureAwait(false);
            }
            finally
            {
                var left = saveTime - clock.GetElapsedTime(from);
                saveTime = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }

        async ValueTask EndRevokedPassAsync(ActivePass running)
        {
            using var lifetime = running.Lifetime;
            Exception? failure = null;

            try
            {
                await Task.WhenAll(running.Cancellation, running.Result).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                failure = exception;
                throw;
            }
            finally
            {
                try
                {
                    await EndAsync(running.Entry).ConfigureAwait(false);
                }
                catch (Exception exception) when (failure is not null)
                {
                    ProcessorFailureException.RecordCleanup(failure, exception);
                }
            }
        }
    }

    sealed class Entry(WorkloadIdentity identity, Assignment assignment)
    {
        internal Assignment Assignment { get; } = assignment;
        internal WorkloadIdentity Identity { get; } = identity;
        internal long StartedInScan { get; init; }
        internal TimeSpan Due { get; set; }
        internal long Order { get; set; }
        internal bool WakeOnCommit { get; set; }
        internal bool WokenDuringPass { get; set; }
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
