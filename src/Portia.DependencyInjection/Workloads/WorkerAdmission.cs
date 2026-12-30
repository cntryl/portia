using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

sealed record CapacityClassifier(
    Func<Exception, IReadOnlyList<string>, string?> Classify, int? PoolSize = null, bool DuringHandling = false,
    string? Dependency = null);

// All queues and counters belong to one worker. No waiter holds a subset of its dependencies.
sealed class WorkerAdmission(
    int maximum,
    TimeProvider clock,
    IEnumerable<CapacityClassifier>? classifiers = null,
    bool hostSized = false,
    IEnumerable<WorkerDependencyCapacity>? dependencyCapacities = null,
    int? startingTarget = null) : IScheduledRequestAdmission
{
    internal const string Events = "events";
    internal const string Projections = "projections";
    internal const string Operations = "operations";
    const string WorkerLimit = "worker";
    const int MaximumQueuedWaiters = 256;
    const int MissingSampleLimit = 30;
    const int CriticalEventsPerPass = 32;

    readonly CapacityClassifier[] _classifiers = [.. classifiers ?? []];
    readonly WorkerDependencyCapacity[] _dependencyCapacities = [.. dependencyCapacities ?? []];
    readonly Lock _sync = new();
    readonly Dictionary<string, Budget> _budgets = [];
    readonly LinkedList<Waiter> _priority = [];
    readonly LinkedList<Waiter> _ordinary = [];
    int _active;
    int _retained;
    int _streak;
    int _target = startingTarget ?? maximum;
    int _hostPressureStreak;
    bool _hostPressureActive;
    bool _memoryCritical;
    bool _memoryEmergency;
    int _reserveRecoverySamples;
    int _missingSamples;
    // Waits use elapsed time. The wall clock is only for reporting, because it can be set back.
    readonly long _started = clock.GetTimestamp();
    TimeSpan _hostRecoveryAt;
    DateTimeOffset _hostAdjustedAt = clock.GetUtcNow();
    string _hostReason = hostSized ? "host_capacity" : "configured";

    internal static WorkerAdmission Create(IServiceProvider services) =>
        Create(services.GetService<PortiaWorkerOptions>(), services.GetService<IWorkerHostPressureSampler>(),
            services.GetService<TimeProvider>() ?? TimeProvider.System, services.GetServices<CapacityClassifier>(),
            services.GetServices<WorkerDependencyCapacity>());

    internal static WorkerAdmission Create(
        PortiaWorkerOptions? options,
        IWorkerHostPressureSampler? sampler,
        TimeProvider clock,
        IEnumerable<CapacityClassifier>? classifiers,
        IEnumerable<WorkerDependencyCapacity>? dependencyCapacities = null
    )
    {
        var configured = options ?? new PortiaWorkerOptions();

        if (configured.HasExplicitMaxConcurrentPasses)
        {
            return new WorkerAdmission(configured.MaxConcurrentPasses, clock, classifiers,
                dependencyCapacities: dependencyCapacities)
            {
                StallThreshold = configured.StallThreshold
            };
        }

        WorkerHostPressureSample sample;

        try
        {
            sample = (sampler ?? new RuntimeWorkerHostPressureSampler()).Sample();
        }
        catch (Exception exception) when (!FatalFailure.Contains(exception))
        {
            sample = new WorkerHostPressureSample(Environment.ProcessorCount, 0, 0, false, false);
            return new WorkerAdmission(sample.ProcessorCeiling(configured.MaxConcurrentPasses), clock, classifiers,
                hostSized: true, dependencyCapacities, startingTarget: 1)
            {
                StallThreshold = configured.StallThreshold
            };
        }

        var maximum = sample.ProcessorCeiling(configured.MaxConcurrentPasses);
        return new WorkerAdmission(maximum, clock, classifiers, hostSized: true,
            dependencyCapacities, startingTarget: sample.RecommendedConcurrency(maximum))
        {
            StallThreshold = configured.StallThreshold
        };
    }

    internal int Maximum { get; } = maximum;

    internal TimeSpan StallThreshold { get; init; } = ProcessorRuntimeStatus.DefaultStallThreshold;

    /// <summary>
    ///     Gives back the capacity of work that has run past the stall threshold. The work keeps running. It can be
    ///     waiting for other work that needs this capacity, which would otherwise never run.
    /// </summary>
    internal void ReleaseStalled()
    {
        List<Permit>? stalled = null;

        lock (_sync)
        {
            foreach (var permit in _held)
            {
                if (clock.GetElapsedTime(permit.Started) >= StallThreshold)
                    (stalled ??= []).Add(permit);
            }
        }

        foreach (var permit in stalled ?? [])
            permit.ReleaseStalled();

        TakeAbandoned()?.Invoke();
    }

    // Projector passes that run without their permit. Each can still hold a connection from a limited pool.
    readonly HashSet<Permit> _detached = [];

    // One at a time, because the first to end can be enough for the work that waits.
    Action? TakeAbandoned()
    {
        lock (_sync)
        {
            Permit? oldest = null;

            foreach (var permit in _detached)
            {
                if (!permit.Abandoned && clock.GetElapsedTime(permit.Started) >= permit.Allowance &&
                    (oldest is null || permit.Started < oldest.Started) && Array.Exists(permit.Budgets, IsStarved))
                {
                    oldest = permit;
                }
            }

            if (oldest is null)
                return null;

            oldest.Abandoned = true;

            // It gets as long to roll back as others had to wait before the next one is ended too.
            foreach (var budget in oldest.Budgets)
                budget.Granted = Elapsed;

            return oldest.Abandon;
        }
    }

    // Others wait, nothing is left, and nobody has got any of it for a whole threshold. While it still changes
    // hands, ending slow work would only throw its progress away.
    bool IsStarved(Budget budget) => budget.Waiting > 0 && budget.Active + budget.Detached >= budget.Ceiling &&
                                     Elapsed - budget.Granted >= StallThreshold;

    // Only work that can be abandoned counts while detached. Waiting for other work could last forever.
    static bool Fits(Budget budget) => budget.Active < budget.Target && budget.Active + budget.Detached < budget.Ceiling;

    void Detach(Permit permit)
    {
        if (!_detached.Add(permit))
            return;

        foreach (var budget in permit.Budgets)
            budget.Detached++;
    }

    void Finish(Permit permit)
    {
        lock (_sync)
        {
            permit.Stalled = false;
            ReleaseDetached(permit);
        }
    }

    void ReleaseDetached(Permit permit)
    {
        if (!_detached.Remove(permit))
            return;

        foreach (var budget in permit.Budgets)
            budget.Detached--;

        Dispatch();
    }

    // Every permit in use. The worker's limit bounds it.
    readonly HashSet<Permit> _held = [];

    Permit Grant(Budget[] budgets, bool continuation)
    {
        if (!continuation)
            _retained++;

        var permit = new Permit(this, budgets, clock.GetTimestamp(), !continuation);
        _ = _held.Add(permit);
        return permit;
    }

    /// <summary>The slots a sharded worker starts passes from. A pass that waits here is waiting for the worker too.</summary>
    internal PassGate Turns { get; } = new(startingTarget ?? maximum);

    // A stalled lease on admission and a live scope are different resource lifetimes.
    bool CanEnter(bool continuation = false) => _active < _target && (continuation || !_memoryCritical || _retained == 0);

    // Shards that stopped starting work because the worker is full. Freed capacity can suit work they have not
    // offered yet, even if it suits none of the passes that are already queued.
    readonly HashSet<Action> _stalled = [];

    internal void WhenNotFull(Action changed)
    {
        lock (_sync)
        {
            if (!CanEnter())
            {
                _ = _stalled.Add(changed);
                return;
            }
        }

        changed();
    }

    internal void StopWatchingCapacity(Action changed)
    {
        lock (_sync)
            _ = _stalled.Remove(changed);
    }

    void SignalStalled()
    {
        if (_stalled.Count == 0 || !CanEnter())
            return;

        // The callbacks only complete a signal whose continuations run elsewhere.
        foreach (var changed in _stalled)
            changed();

        _stalled.Clear();
    }

    internal bool IsFull
    {
        get
        {
            lock (_sync)
                return !CanEnter();
        }
    }

    internal int? PoolLimit => _classifiers.Select(item => item.PoolSize).Where(size => size < Maximum).Min();

    internal ProcessorAdmissionStatus[] Observe(string[] dependencies)
    {
        lock (_sync)
        {
            return Array.ConvertAll(dependencies, name =>
            {
                var b = GetBudget(name);
                return new ProcessorAdmissionStatus(name, b.Target, Maximum, b.Active, b.Waiting, b.Adjusted,
                    b.Reason);
            });
        }
    }

    internal ProcessorWorkerAdmissionStatus ObserveWorker()
    {
        lock (_sync)
        {
            return new ProcessorWorkerAdmissionStatus(_target, Maximum, _active,
                _priority.Count + _ordinary.Count + Turns.Waiting, _hostAdjustedAt, _hostReason);
        }
    }

    internal int RetainedPasses
    {
        get
        {
            lock (_sync)
                return _retained;
        }
    }

    // Publishing with every sample keeps the gauges current for a listener that attaches later.
    internal void ObserveHostPressure(WorkerHostPressureSample sample)
    {
        ApplyHostPressure(sample);
        int target;
        bool memoryPaused;

        lock (_sync)
            (target, memoryPaused) = (_target, _memoryEmergency);

        AdmissionMetrics.RecordLimit(target, Maximum, memoryPaused);
    }

    /// <summary>Keep emergency protection until a fresh reading confirms the reserve.</summary>
    internal void ObserveMissingSample()
    {
        int target;

        lock (_sync)
        {
            _hostPressureStreak = 0;
            _reserveRecoverySamples = 0;

            if (_memoryEmergency || _memoryCritical || _missingSamples >= MissingSampleLimit ||
                ++_missingSamples < MissingSampleLimit)
            {
                return;
            }

            _hostPressureActive = false;
            target = _target = 1;
            Turns.SetMaximum(1);
            _hostReason = "host_pressure_unknown";
            _hostAdjustedAt = clock.GetUtcNow();
            Dispatch();
        }

        AdmissionMetrics.RecordLimit(target, Maximum, false);
        AdmissionMetrics.Record("host_recovery");
    }

    void ApplyHostPressure(WorkerHostPressureSample sample)
    {
        lock (_sync)
        {
            _missingSamples = 0;

            if (_memoryEmergency)
            {
                if (!sample.TrustedMemoryHeadroom || sample.AvailableMemoryBytes <= 2 * sample.EmergencyReserve)
                {
                    _reserveRecoverySamples = 0;
                    return;
                }

                if (++_reserveRecoverySamples < 2)
                    return;

                _memoryEmergency = false;
                SetHostTarget(1, "host_memory_critical", "host_recovery");
                return;
            }

            if (sample.MemoryEmergency)
            {
                _memoryEmergency = true;
                _memoryCritical = true;
                _hostPressureActive = true;
                _reserveRecoverySamples = 0;
                SetHostTarget(0, "host_memory_emergency", "host_reduction");
                return;
            }

            if (sample.MemoryLimitBytes > 0 && sample.AvailableMemoryBytes <= sample.MemoryLimitBytes / (_memoryCritical ? 10 : 20))
            {
                _memoryCritical = true;
                _hostPressureActive = true;
                SetHostTarget(1, "host_memory_critical", "host_reduction");
                return;
            }

            if (_memoryCritical)
            {
                // Unknown headroom cannot justify increasing the memory commitment.
                if (!sample.TrustedMemoryHeadroom && sample.MemoryLimitBytes <= 0)
                    return;

                _memoryCritical = false;
                SetHostTarget(1, "host_memory_recovery", "host_recovery");
                return;
            }

            var ceiling = hostSized ? sample.RecommendedConcurrency(Maximum) : Maximum;
            var reason = sample.PressureReason;

            if (reason is not null)
            {
                if (++_hostPressureStreak < 2)
                    return;

                _hostPressureStreak = 0;
                var next = Math.Min(ceiling, Math.Max(1, _target / 2));
                var hostReason = $"host_{reason}";

                if (_hostPressureActive && next == _target && _hostReason == hostReason)
                    return;

                _hostPressureActive = true;
                SetHostTarget(next, hostReason, "host_reduction");
                return;
            }

            _hostPressureStreak = 0;

            if (_target > ceiling)
            {
                SetHostTarget(ceiling, "host_capacity", "host_reduction");
                return;
            }

            if ((!_hostPressureActive && _target >= ceiling) || Elapsed < _hostRecoveryAt)
                return;

            _hostPressureActive = false;
            SetHostTarget(_target < ceiling ? _target + 1 : _target, "host_recovery", "host_recovery");
        }
    }

    void SetHostTarget(int target, string reason, string decision)
    {
        if (_target == target && _hostReason == reason)
            return;

        _target = target;
        _hostReason = reason;
        _hostAdjustedAt = clock.GetUtcNow();
        _hostRecoveryAt = Elapsed + TimeSpan.FromSeconds(1);
        Turns.SetMaximum(Math.Max(1, target));
        Dispatch();
        AdmissionMetrics.Record(decision);
    }

    TimeSpan Elapsed => clock.GetElapsedTime(_started);

    internal long PassStarted() => clock.GetTimestamp();

    internal bool ShouldYield(long started)
    {
        lock (_sync)
        {
            return _memoryCritical ||
                   (_priority.Count != 0 || _ordinary.Count != 0 || Turns.Waiting != 0) &&
                   clock.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(100);
        }
    }

    internal ProjectionRunOptions LimitProcessing(ProjectionRunOptions processing)
    {
        lock (_sync)
        {
            if (_memoryCritical)
            {
                return processing with
                {
                    MaxBatchSize = Math.Min(processing.MaxBatchSize, CriticalEventsPerPass),
                    MaxEventsPerPass = Math.Min(processing.MaxEventsPerPass, CriticalEventsPerPass)
                };
            }

            if (!_hostPressureActive && _target >= Maximum)
                return processing;

            var baseline = _hostPressureActive && Maximum == 1 ? 2 : Maximum;
            return processing with
            {
                MaxBatchSize = Math.Max(1, (int)((long)processing.MaxBatchSize * _target / baseline)),
                MaxEventsPerPass = Math.Max(1, (int)((long)processing.MaxEventsPerPass * _target / baseline))
            };
        }
    }

    internal void Register(IEnumerable<string> dependencies)
    {
        lock (_sync)
        {
            foreach (var name in dependencies)
                _ = GetBudget(name);
        }
    }

    internal Dictionary<string, int> Targets()
    {
        lock (_sync)
            return _budgets.ToDictionary(pair => pair.Key, pair => pair.Value.Target, StringComparer.Ordinal);
    }

    internal async Task<Permit> EnterAsync(
        string[] dependencies,
        bool priority,
        CancellationToken ct,
        Func<bool>? wake = null,
        bool continuation = false
    )
    {
        while (true)
        {
            if (await TryEnterAsync(dependencies, priority, ct, wake, continuation).ConfigureAwait(false) is { } permit)
                return permit;

            await Task.Delay(TimeSpan.FromMilliseconds(10), clock, ct).ConfigureAwait(false);
        }
    }

    internal async Task<Permit?> TryEnterAsync(
        string[] dependencies,
        bool priority,
        CancellationToken ct,
        Func<bool>? wake = null,
        bool continuation = false
    )
    {
        ct.ThrowIfCancellationRequested();
        var started = clock.GetTimestamp();
        LinkedListNode<Waiter> node;
        string waitingFor;

        lock (_sync)
        {
            var budgets = Array.ConvertAll(dependencies, GetBudget);

            // A queue full of work for one dependency does not refuse work that can start at once.
            if (!continuation && _priority.Count + _ordinary.Count >= MaximumQueuedWaiters &&
                (!CanEnter() || !Array.TrueForAll(budgets, Fits)))
            {
                return null;
            }

            node = (priority ? _priority : _ordinary).AddLast(new Waiter(budgets, wake, continuation));

            foreach (var budget in budgets)
            {
                budget.Waiting++;

                if (budget.Active >= budget.Target)
                    budget.Saturated ??= Elapsed;
            }

            Dispatch();
            waitingFor = !CanEnter(continuation)
                ? WorkerLimit
                : Array.Find(budgets, static budget => !Fits(budget))?.Name ?? WorkerLimit;
        }

        if (node.Value.Ready.Task.IsCompleted)
            return await node.Value.Ready.Task.ConfigureAwait(false);

        AdmissionMetrics.Record("saturation");
        return await WaitAsync(node, waitingFor, started, ct).ConfigureAwait(false);
    }

    // A firing is not delivered again, so it waits for its turn. It gives up in the end, because later firings of
    // its route wait behind it.
    async ValueTask<IScheduledRequestPermit?> IScheduledRequestAdmission.EnterScheduleAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (_hostPressureActive)
                return null;
        }

        // Stalled work gives its capacity back within a second of the threshold. The firing outlasts that.
        var grace = TimeSpan.FromSeconds(2);
        var chunk = TimeSpan.FromDays(1);
        var deadline = StallThreshold > TimeSpan.MaxValue - grace ? TimeSpan.MaxValue : StallThreshold + grace;
        var started = clock.GetTimestamp();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ITimer? timer = null;
        timer = clock.CreateTimer(_ => CheckDeadline(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        await using var disposeTimer = timer.ConfigureAwait(false);
        CheckDeadline();

        try
        {
            return await EnterAsync([Operations], true, waiting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && waiting.IsCancellationRequested)
        {
            return null;
        }

        void CheckDeadline()
        {
            var remaining = deadline - clock.GetElapsedTime(started);

            if (remaining <= TimeSpan.Zero)
            {
                waiting.Cancel();
                return;
            }

            // Round up so a sub-millisecond remainder cannot keep firing an immediate timer.
            var delay = TimeSpan.FromMilliseconds(Math.Ceiling(Math.Min(remaining.TotalMilliseconds, chunk.TotalMilliseconds)));
            _ = timer!.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    Budget GetBudget(string name)
    {
        if (!_budgets.TryGetValue(name, out var budget))
        {
            var poolMaximum = _classifiers.Where(classifier => classifier.Dependency == name &&
                                                               classifier.PoolSize is > 0)
                .Select(classifier => classifier.PoolSize!.Value)
                .Append(Maximum)
                .Min();
            var dependencyMaximum = _dependencyCapacities.Where(capacity => capacity.Dependency == name &&
                                                                            capacity.MaximumConcurrency is > 0)
                .Select(capacity => capacity.MaximumConcurrency!.Value)
                .Append(Maximum)
                .Min();
            var maximum = Math.Min(poolMaximum, dependencyMaximum);
            var initial = Math.Min(4, maximum);
            var reason = poolMaximum == maximum && maximum < Maximum ? "provider_pool" :
                dependencyMaximum == maximum && maximum < Maximum ? "dependency_capacity" : "cold_start";
            _budgets.Add(name, budget = new Budget(name, initial, maximum, clock.GetUtcNow(), reason)
            {
                Ceiling = _classifiers.Where(classifier => classifier.Dependency == name && classifier.PoolSize is > 0)
                    .Select(classifier => classifier.PoolSize!.Value)
                    .Concat(_dependencyCapacities.Where(capacity => capacity.Dependency == name && capacity.MaximumConcurrency is > 0)
                        .Select(capacity => capacity.MaximumConcurrency!.Value))
                    .DefaultIfEmpty(int.MaxValue).Min()
            });
        }

        return budget;
    }

    async Task<Permit> WaitAsync(LinkedListNode<Waiter> node, string waitingFor, long started, CancellationToken ct)
    {
        await using var cancellation = ct.Register(() =>
        {
            lock (_sync)
            {
                if (node.List is null)
                    return;

                Remove(node);
                _ = node.Value.Ready.TrySetCanceled(ct);
            }
        }).ConfigureAwait(false);
        var permit = await node.Value.Ready.Task.ConfigureAwait(false);
        AdmissionMetrics.RecordWait(waitingFor, clock.GetElapsedTime(started));
        return permit;
    }

    static void Remove(LinkedListNode<Waiter> node)
    {
        node.List!.Remove(node);

        foreach (var budget in node.Value.Budgets)
        {
            if (--budget.Waiting == 0)
                budget.Saturated = null;
        }
    }

    LinkedListNode<Waiter>? Eligible(LinkedList<Waiter> queue)
    {
        for (var node = queue.First; node is not null; node = node.Next)
        {
            if (CanEnter(node.Value.Continuation) && Array.TrueForAll(node.Value.Budgets, Fits))
                return node;
        }

        return null;
    }

    void Dispatch()
    {
        if (_active >= _target)
            return;

        for (var candidate = _ordinary.First; candidate is not null;)
        {
            var current = candidate;
            candidate = current.Next;

            if (current.Value.Promoted)
            {
                _ordinary.Remove(current);
                _priority.AddLast(current);
            }
        }

        while (_active < _target)
        {
            var node = _streak == 8 ? Eligible(_ordinary) : null;
            node ??= Eligible(_priority) ?? Eligible(_ordinary);

            if (node is null)
                break;

            _streak = node.List == _priority ? Math.Min(8, _streak + 1) : 0;
            Remove(node);
            _active++;

            foreach (var budget in node.Value.Budgets)
            {
                budget.Active++;
                budget.Granted = Elapsed;
            }

            node.Value.Ready.SetResult(Grant(node.Value.Budgets, node.Value.Continuation));
        }

        SignalStalled();
    }

    void Release(Permit permit, Budget[] budgets, bool stalled)
    {
        lock (_sync)
        {
            _ = _held.Remove(permit);

            if (stalled)
            {
                permit.Stalled = true;

                if (permit.Abandon is not null)
                    Detach(permit);
            }

            foreach (var budget in budgets)
                budget.Active--;

            _active--;
            Dispatch();

            foreach (var budget in budgets)
            {
                if (budget.Active < budget.Target || budget.Waiting == 0)
                    budget.Saturated = null;
            }
        }
    }

    void Feedback(Budget budget, long generation, bool pressure)
    {
        lock (_sync)
        {
            if (budget.Generation != generation)
                return;

            var now = Elapsed;

            if (pressure)
            {
                budget.Generation++;
                budget.Target = Math.Max(1, budget.Target / 2);
                budget.Reason = "capacity";
                budget.Resume = now + TimeSpan.FromSeconds(2);
            }
            else if (budget.Target < budget.MaximumTarget && budget.Active >= budget.Target && budget.Waiting > 0 &&
                     budget.Saturated is { } since && now - since >= TimeSpan.FromSeconds(1) && now >= budget.Resume)
            {
                budget.Target++;
                budget.Reason = "recovery";
                budget.Resume = now + TimeSpan.FromSeconds(1);
            }
            else
            {
                return;
            }

            budget.Adjusted = clock.GetUtcNow();
            budget.Saturated = now;
        }

        AdmissionMetrics.Record(pressure ? "reduction" : "recovery");
    }

    sealed class Waiter(Budget[] budgets, Func<bool>? wake, bool continuation)
    {
        internal bool Promoted => wake?.Invoke() == true;
        internal bool Continuation { get; } = continuation;
        internal Budget[] Budgets { get; } = budgets;
        internal TaskCompletionSource<Permit> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class Budget(string name, int target, int maximumTarget, DateTimeOffset now, string reason)
    {
        internal string Name { get; } = name;
        internal int Target = target;
        internal int MaximumTarget { get; } = maximumTarget;

        /// <summary>The declared size of the resource, which target and worker size can be below.</summary>
        internal int Ceiling { get; init; }
        internal int Active;
        internal int Waiting;
        internal int Detached;
        internal TimeSpan Granted;
        internal long Generation;
        internal string Reason = reason;
        internal TimeSpan? Saturated;
        internal TimeSpan Resume;
        internal DateTimeOffset Adjusted = now;
    }

    internal sealed class Permit(WorkerAdmission owner, Budget[] budgets, long started, bool ownsScope) : IDisposable, IScheduledRequestPermit
    {
        internal long Started { get; } = started;
        internal Budget[] Budgets { get; } = budgets;

        // The admission's lock guards these.
        internal Action? Abandon { get; private set; }
        internal TimeSpan Allowance { get; private set; }
        internal bool Abandoned { get; set; }
        internal bool Stalled { get; set; }

        /// <summary>
        ///     Lets the worker end the work when it has run for longer than its allowance and holds the last of a
        ///     limited resource that other work waits for. Only for work that leaves nothing behind when it ends.
        /// </summary>
        internal void OnAbandoned(Action abandon, TimeSpan allowance)
        {
            lock (owner._sync)
            {
                (Abandon, Allowance) = (abandon, allowance);

                if (Stalled)
                    owner.Detach(this);
            }
        }

        /// <summary>Ends the connection-using phase while ordinary scope cleanup continues.</summary>
        internal void EndAbandonment()
        {
            lock (owner._sync)
            {
                Abandon = null;
                owner.ReleaseDetached(this);
            }
        }

        readonly Lock _callback = new();
        Action? _stalled;
        bool _taken;

        /// <summary>
        ///     Sets what to do when the worker takes the permit back from work that is still running. It runs at once
        ///     if that already happened.
        /// </summary>
        internal void OnStalled(Action stalled)
        {
            lock (_callback)
            {
                _stalled = stalled;

                if (!_taken)
                    return;
            }

            stalled();
        }

        internal void ReleaseStalled()
        {
            // One step under the lock, so an owner that disposes the permit meanwhile finds it detached and ends it.
            lock (owner._sync)
            {
                if (!TryRelease(true))
                    return;
            }

            Action? stalled;

            lock (_callback)
                (_taken, stalled) = (true, _stalled);

            stalled?.Invoke();
        }

        readonly long[] _generations = Array.ConvertAll(budgets, static b => b.Generation);

        internal void Pressure(string name)
        {
            for (var i = 0; i < Budgets.Length; i++)
            {
                if (Budgets[i].Name == name)
                    owner.Feedback(Budgets[i], _generations[i], true);
            }
        }

        internal void Fail(Exception error)
        {
            var dependencies = Array.ConvertAll(Budgets, static b => b.Name);
            var handling = false;

            for (var cause = error; cause is not null; cause = cause.InnerException)
            {
                // A timeout does not say which resource was short. The next host sample measures the pressure.
                if (cause is OperationCanceledException or TimeoutException or
                    ProcessorFailureException { CommitOutcomeUnknown: true } or
                    ProcessorFailureException { Error: not null })
                {
                    return;
                }

                handling |= cause is ProcessorFailureException { Stage: ProcessorFailureStage.Handling };

                foreach (var classifier in owner._classifiers)
                {
                    if (handling && !classifier.DuringHandling)
                        continue;

                    if (classifier.Classify(cause, dependencies) is { } name &&
                        Array.IndexOf(dependencies, name) >= 0)
                    {
                        Pressure(name);
                        return;
                    }
                }

                foreach (var capacity in owner._dependencyCapacities)
                {
                    if ((handling && !capacity.DuringHandling) ||
                        Array.IndexOf(dependencies, capacity.Dependency) < 0 ||
                        capacity.IsCapacityFailure?.Invoke(cause) != true)
                    {
                        continue;
                    }

                    Pressure(capacity.Dependency);
                    return;
                }
            }
        }

        internal void Succeed()
        {
            for (var i = 0; i < Budgets.Length; i++)
                owner.Feedback(Budgets[i], _generations[i], false);
        }

        void IScheduledRequestPermit.Succeed() => Succeed();

        void IScheduledRequestPermit.Fail(Exception error) => Fail(error);

        int _disposed;
        bool _finished;

        // Schema preparation keeps the scope and releases its processing capacity.
        internal void ReleaseForPreparation()
        {
            EndAbandonment();
            _ = TryRelease(false);
        }

        public void Dispose()
        {
            lock (owner._sync)
            {
                if (_finished)
                    return;

                _finished = true;

                if (ownsScope)
                    owner._retained--;

                if (!TryRelease(false))
                {
                    owner.Finish(this);
                    owner.Dispatch();
                }
            }
        }

        bool TryRelease(bool stalled)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return false;

            owner.Release(this, Budgets, stalled);
            return true;
        }
    }
}
