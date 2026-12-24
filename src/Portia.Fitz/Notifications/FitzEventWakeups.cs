using System.Runtime.ExceptionServices;

namespace Cntryl.Portia;

sealed class FitzEventWakeups(IStreamClient streams, TimeProvider clock)
{
    readonly IStreamClient _streams = streams;
    readonly Lock _subscriptionsGate = new();
    readonly Dictionary<string, SharedWakeupSubscription> _subscriptions = [];
    ITimer? _connectionWatch;

    internal int ActivePatternCount
    {
        get
        {
            lock (_subscriptionsGate)
                return _subscriptions.Values.Sum(subscription => subscription.ActivePatternCount);
        }
    }

    /// <summary>
    ///     Watches the client connection and wakes every subscription after it reconnects. Fitz restores
    ///     subscriptions silently, so commits made while disconnected raise no notification; a wakeup makes
    ///     each subscriber re-read durable state instead of waiting for its backstop.
    /// </summary>
    internal IDisposable WatchConnection(Func<ConnectionState> state, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var period = interval ?? TimeSpan.FromMilliseconds(500);
        var interrupted = 0;
        // The notifier holds the timer so it lives as long as the store's subscriptions do.
        return _connectionWatch = clock.CreateTimer(_ =>
        {
            if (state() != ConnectionState.Authenticated)
                _ = Interlocked.Exchange(ref interrupted, 1);
            else if (Interlocked.Exchange(ref interrupted, 0) == 1)
                SignalGap();
        }, null, period, period);
    }

    void SignalGap()
    {
        SharedWakeupSubscription[] subscriptions;

        lock (_subscriptionsGate)
            subscriptions = [.. _subscriptions.Values];

        foreach (var subscription in subscriptions)
            subscription.Wake();
    }

    internal async ValueTask<IDomainEventSubscription> SubscribeAsync(
        EventStreamPattern pattern,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);
        // One broker subscription per realm keeps wildcard registrations proportional to tenants.
        var route = $"stream://{pattern.Realm}/*/*";

        while (true)
        {
            SharedWakeupSubscription.Subscription subscription;
            SharedWakeupSubscription? start = null;
            Task? closing = null;

            lock (_subscriptionsGate)
            {
                if (!_subscriptions.TryGetValue(route, out var wakeups) ||
                    (!wakeups.TrySubscribe(pattern, out subscription, out closing) && closing is null))
                {
                    wakeups = new SharedWakeupSubscription(this, route);
                    _subscriptions[route] = wakeups;
                    subscription = wakeups.Subscribe(pattern);
                    start = wakeups;
                }
            }

            if (closing is not null)
            {
                await closing.WaitAsync(ct).ConfigureAwait(false);
                lock (_subscriptionsGate)
                {
                    if (_subscriptions.TryGetValue(route, out var wakeups) &&
                        wakeups.Closed == closing)
                    {
                        _ = _subscriptions.Remove(route);
                    }
                }

                continue;
            }

            start?.Start();

            try
            {
                await subscription.StartedAsync(ct).ConfigureAwait(false);
                return subscription;
            }
            catch
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    Task Release(SharedWakeupSubscription wakeups, SharedWakeupSubscription.Signal signal)
    {
        Task closing;

        lock (_subscriptionsGate)
        {
            if (!wakeups.Release(signal))
                return Task.CompletedTask;

            closing = wakeups.DisposeAsync().AsTask();
        }

        return RemoveAfterCloseAsync(wakeups, closing);
    }

    async Task RemoveAfterCloseAsync(SharedWakeupSubscription wakeups, Task closing)
    {
        try
        {
            await closing.ConfigureAwait(false);
        }
        finally
        {
            lock (_subscriptionsGate)
            {
                if (_subscriptions.TryGetValue(wakeups.Pattern, out var current) &&
                    ReferenceEquals(current, wakeups))
                {
                    _ = _subscriptions.Remove(wakeups.Pattern);
                }
            }
        }
    }

    // One broker subscription per tenant realm, shared by every pattern subscribed in that realm. Each
    // pattern has its own wake-up signal: a commit wakes the patterns its concrete route matches, and a
    // gap (overflow, resubscription, reconnect) or an unrecognized route wakes them all.
    sealed class SharedWakeupSubscription : IAsyncDisposable
    {
        readonly CancellationTokenSource _lifetime = new();
        readonly FitzEventWakeups _owner;
        readonly Lock _gate = new();
        readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly Dictionary<string, Signal> _signals = [with(StringComparer.Ordinal)];
        Exception? _failure;
        bool _closed;
        Task? _closeTask;
        TaskCompletionSource? _pump;
        Task _run = Task.CompletedTask;
        FitzWakeupSubscription<StreamCommitEvent>? _wakeups;
        int _logicalSubscribers;
        int _passiveSubscribers;

        public SharedWakeupSubscription(FitzEventWakeups owner, string pattern)
        {
            _owner = owner;
            Pattern = pattern;
        }

        public string Pattern { get; }

        public int ActivePatternCount
        {
            get
            {
                lock (_gate)
                    return _signals.Count;
            }
        }

        public void Start()
        {
            lock (_gate)
                _run = RunAsync();
        }

        public Subscription Subscribe(EventStreamPattern pattern)
        {
            lock (_gate)
            {
                if (_closed || _failure is not null)
                    throw new InvalidOperationException("The shared Fitz subscription is no longer available.");

                return NewSubscription(pattern);
            }
        }

        public Task? Closed
        {
            get
            {
                lock (_gate)
                    return _closed ? _closeTask : null;
            }
        }

        public bool TrySubscribe(EventStreamPattern pattern, out Subscription subscription, out Task? closing)
        {
            lock (_gate)
            {
                if (!_closed && _failure is null)
                {
                    subscription = NewSubscription(pattern);
                    closing = null;
                    return true;
                }

                subscription = null!;
                closing = _closed ? _closeTask : null;
                return false;
            }
        }

        // Called under _gate.
        Subscription NewSubscription(EventStreamPattern pattern)
        {
            var key = pattern.ToString();

            if (!_signals.TryGetValue(key, out var signal))
                _signals[key] = signal = new Signal(key, pattern);

            checked
            {
                signal.Subscribers++;
                _logicalSubscribers++;
            }

            return new Subscription(this, signal, signal.Version);
        }

        public bool Release(Signal signal)
        {
            TaskCompletionSource[] waiting;
            bool close;

            lock (_gate)
            {
                if (_closed)
                    return false;

                signal.Subscribers--;
                _logicalSubscribers--;

                if (signal.Subscribers == 0)
                {
                    // The shared realm stream can outlive this pattern. Retire the signal so transient
                    // exact-stream subscriptions do not accumulate for the life of the realm.
                    signal.Closed = true;

                    if (_signals.TryGetValue(signal.Key, out var current) && ReferenceEquals(current, signal))
                        _ = _signals.Remove(signal.Key);
                }

                close = _logicalSubscribers == 0;

                if (close)
                {
                    _closed = true;
                    waiting = [.. _signals.Values.Select(item => item.Changed), signal.Changed];
                }
                else
                {
                    waiting = signal.Subscribers == 0 ? [signal.Changed] : [];
                }
            }

            foreach (var changed in waiting)
                _ = changed.TrySetResult();

            return close;
        }

        public Task StartedAsync(CancellationToken ct) => _started.Task.WaitAsync(ct);

        public ValueTask DisposeAsync() => new(Close());

        Task Close()
        {
            lock (_gate)
                return _closeTask ??= CloseAsync();
        }

        async Task CloseAsync()
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);

            FitzWakeupSubscription<StreamCommitEvent>? wakeups;
            lock (_gate)
                wakeups = _wakeups;

            if (wakeups is not null)
                await wakeups.DisposeAsync().ConfigureAwait(false);
            else
                await _run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task RunAsync()
        {
            FitzWakeupSubscription<StreamCommitEvent>? wakeups = null;

            try
            {
                wakeups = await FitzWakeupSubscription<StreamCommitEvent>.SubscribeAsync(
                        async token => await _owner._streams.SubscribeAsync(Pattern, token).ConfigureAwait(false),
                        "The Fitz stream subscription ended without cancellation.", _lifetime.Token)
                    .ConfigureAwait(false);
                bool closed;

                lock (_gate)
                {
                    closed = _closed;

                    if (!closed)
                        _wakeups = wakeups;
                }

                if (closed)
                {
                    await wakeups.DisposeAsync().ConfigureAwait(false);
                    _ = _started.TrySetCanceled(_lifetime.Token);
                    return;
                }

                _ = _started.TrySetResult();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                _ = _started.TrySetCanceled(_lifetime.Token);
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }

        async Task PumpAsync(TaskCompletionSource reservation)
        {
            try
            {
                FitzWakeupSubscription<StreamCommitEvent>? wakeups;
                lock (_gate)
                    wakeups = _wakeups;

                if (wakeups is null)
                    return;

                var routes = new List<string>();
                var gap = false;
                await wakeups.WaitAsync(_lifetime.Token, commit =>
                    {
                        routes.Add(commit.Route);
                        gap |= commit.NotificationGap is not null;
                    }, () => gap = true)
                    .ConfigureAwait(false);
                Broadcast(gap ? null : routes);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
            finally
            {
                TaskCompletionSource? next = null;

                lock (_gate)
                {
                    if (ReferenceEquals(_pump, reservation))
                        _pump = next = _passiveSubscribers > 0 && !_closed && _failure is null ? NewSignal() : null;
                }

                _ = reservation.TrySetResult();

                if (next is not null)
                    _ = Task.Run(() => PumpAsync(next));
            }
        }

        internal void Wake() => Broadcast(null);

        // Null routes mean a gap: every pattern may have missed commits.
        void Broadcast(List<string>? routes)
        {
            var woken = new List<TaskCompletionSource>();
            var callbacks = new List<Action>();

            lock (_gate)
            {
                if (_closed)
                    return;

                foreach (var signal in _signals.Values)
                {
                    if (routes is not null && !routes.Exists(route => Matches(route, signal.Pattern)))
                        continue;

                    checked
                    {
                        signal.Version++;
                    }

                    woken.Add(signal.Changed);
                    signal.Changed = NewSignal();

                    if (signal.Callbacks is { } registered)
                        callbacks.AddRange(registered);
                }
            }

            foreach (var changed in woken)
                _ = changed.TrySetResult();

            foreach (var callback in callbacks)
                callback();
        }

        static bool Matches(string route, EventStreamPattern pattern)
        {
            try
            {
                return FitzEventStreamPatternOffsets.Matches(EventStreamAddress.Parse(route), pattern);
            }
            catch (FormatException)
            {
                // A route the store cannot read could belong to any pattern, so it wakes them all.
                return true;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        void Fail(Exception exception)
        {
            TaskCompletionSource[] waiting;
            Action[] callbacks;

            lock (_gate)
            {
                if (_closed)
                    return;

                _failure = exception;
                waiting = [.. _signals.Values.Select(signal => signal.Changed)];
                callbacks = [.. _signals.Values.SelectMany(signal => signal.Callbacks ?? [])];
            }

            _ = _started.TrySetException(exception);

            foreach (var changed in waiting)
                _ = changed.TrySetResult();

            foreach (var callback in callbacks)
                callback();
        }

        bool TryWatch(Signal signal, Action wake, ref long version)
        {
            TaskCompletionSource? start = null;
            bool missed;

            lock (_gate)
            {
                if (_closed || signal.Closed || _failure is not null)
                    return false;

                // The callback stays registered between passes and runs for every later commit. Only the first
                // watch can have missed one.
                var first = (signal.Callbacks ??= []).Add(wake);

                if (first)
                    _passiveSubscribers++;

                missed = first && version < signal.Version;
                version = signal.Version;

                if (_pump is null)
                    _pump = start = NewSignal();
            }

            if (start is not null)
                _ = PumpAsync(start);

            if (missed)
                wake();

            return true;
        }

        void StopWatching(Signal signal, Action wake)
        {
            lock (_gate)
            {
                if (signal.Callbacks?.Remove(wake) == true)
                    _passiveSubscribers--;
            }
        }

        public void Wait(Signal signal, ref long version, out Task changed, out Exception? failure, out bool closed)
        {
            TaskCompletionSource? start = null;

            lock (_gate)
            {
                failure = _failure;
                closed = _closed;

                if (_closed)
                {
                    changed = _pump?.Task ?? _closeTask ?? _run;
                    return;
                }

                if (signal.Closed)
                {
                    closed = true;
                    changed = Task.CompletedTask;
                    return;
                }

                if (version < signal.Version)
                {
                    version = signal.Version;
                    changed = Task.CompletedTask;
                    return;
                }

                if (failure is not null)
                {
                    changed = signal.Changed.Task;
                    return;
                }

                // The waiter that starts the reader must also see a read finish without a matching commit.
                if (_pump is null)
                    _pump = start = NewSignal();

                // All readers of this pattern race the same two signals. A caller timing out
                // abandons only its own WaitAsync wrapper, never another race retained until
                // the next broker commit. The caller still checks its own version on return.
                if (signal.Waiting is not { IsCompleted: false })
                    signal.Waiting = Task.WhenAny(signal.Changed.Task, _pump.Task);

                changed = signal.Waiting;
            }

            if (start is not null)
                _ = PumpAsync(start);
        }

        static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal sealed class Signal(string key, EventStreamPattern pattern)
        {
            internal string Key { get; } = key;
            internal EventStreamPattern Pattern { get; } = pattern;
            internal long Version { get; set; }
            internal int Subscribers { get; set; }
            internal bool Closed { get; set; }
            internal TaskCompletionSource Changed { get; set; } = NewSignal();
            internal Task? Waiting { get; set; }
            internal HashSet<Action>? Callbacks { get; set; }
        }

        public sealed class Subscription : IDomainEventSubscription, IWorkloadWakeSubscription
        {
            readonly SharedWakeupSubscription _owner;
            readonly Signal _signal;
            readonly SemaphoreSlim _wait = new(1, 1);
            long _observedVersion;
            int _disposed;
            Action? _wake;

            public Subscription(SharedWakeupSubscription owner, Signal signal, long observedVersion)
            {
                _owner = owner;
                _signal = signal;
                _observedVersion = observedVersion;
            }

            public Task StartedAsync(CancellationToken ct) => _owner.StartedAsync(ct);

            public bool TryWatch(Action wake)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return false;

                if (_wake is not null && _wake != wake)
                    _owner.StopWatching(_signal, _wake);

                _wake = wake;
                return _owner.TryWatch(_signal, wake, ref _observedVersion);
            }

            public async ValueTask WaitAsync(CancellationToken ct = default)
            {
                await _wait.WaitAsync(ct).ConfigureAwait(false);

                try
                {
                    while (true)
                    {
                        _owner.Wait(_signal, ref _observedVersion, out var changed, out var failure, out var closed);

                        if (closed)
                        {
                            await changed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                            return;
                        }

                        if (ReferenceEquals(changed, Task.CompletedTask))
                            return;

                        if (failure is not null)
                            ExceptionDispatchInfo.Capture(failure).Throw();

                        await changed.WaitAsync(ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _ = _wait.Release();
                }
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return ValueTask.CompletedTask;

                if (_wake is not null)
                    _owner.StopWatching(_signal, _wake);

                return new ValueTask(_owner._owner.Release(_owner, _signal));
            }
        }
    }
}
