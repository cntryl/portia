using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

interface IAdmissionCoordinator
{
    WorkerAdmission Admission { set; }
}

readonly record struct PeerTarget(int Target, DateTimeOffset Observed);
sealed record CapacityClassifier(
    Func<Exception, IReadOnlyList<string>, string?> Classify, int? PoolSize = null, bool DuringHandling = false,
    string? Dependency = null);

// All queues and counters belong to one worker. No waiter holds a subset of its dependencies.
sealed class WorkerAdmission(
    int maximum,
    TimeProvider clock,
    IEnumerable<CapacityClassifier>? classifiers = null,
    bool hostSized = false,
    IEnumerable<WorkerDependencyCapacity>? dependencyCapacities = null) : IScheduledRequestAdmission
{
    internal const string Events = "events";
    internal const string Projections = "projections";
    internal const string Operations = "operations";
    const string WorkerLimit = "worker";
    const int MaximumQueuedWaiters = 256;

    readonly CapacityClassifier[] _classifiers = [.. classifiers ?? []];
    readonly WorkerDependencyCapacity[] _dependencyCapacities = [.. dependencyCapacities ?? []];
    readonly Lock _sync = new();
    readonly Dictionary<string, Budget> _budgets = [];
    readonly LinkedList<Waiter> _priority = [];
    readonly LinkedList<Waiter> _ordinary = [];
    int _active;
    int _streak;
    int _target = maximum;
    int _hostPressureStreak;
    bool _hostPressureActive;
    bool _memoryPaused;
    DateTimeOffset _hostRecoveryAt;
    DateTimeOffset _hostAdjustedAt = clock.GetUtcNow();
    string _hostReason = hostSized ? "host_capacity" : "configured";
    WorkerHostPressureSample? _lastHostSample;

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
                dependencyCapacities: dependencyCapacities);
        }

        var maximum = (sampler ?? new RuntimeWorkerHostPressureSampler()).Sample()
            .RecommendedConcurrency(configured.MaxConcurrentPasses);
        return new WorkerAdmission(maximum, clock, classifiers, hostSized: true,
            dependencyCapacities: dependencyCapacities);
    }

    internal int Maximum { get; } = maximum;
    internal int? PoolLimit => _classifiers.Select(item => item.PoolSize).Where(size => size < Maximum).Min();

    internal ProcessorAdmissionStatus[] Observe(string[] dependencies)
    {
        lock (_sync)
        {
            return Array.ConvertAll(dependencies, name =>
            {
                var b = GetBudget(name);
                return new ProcessorAdmissionStatus(name, b.Target, Maximum, b.Active, b.Waiting, b.Adjusted,
                    b.Reason, b.Start, b.Observed, b.Fallback);
            });
        }
    }

    internal ProcessorWorkerAdmissionStatus ObserveWorker()
    {
        lock (_sync)
        {
            return new ProcessorWorkerAdmissionStatus(_target, Maximum, _active,
                _priority.Count + _ordinary.Count, _hostAdjustedAt, _hostReason);
        }
    }

    // Publishing with every sample keeps the gauges current for a listener that attaches later.
    internal void ObserveHostPressure(WorkerHostPressureSample sample)
    {
        ApplyHostPressure(sample);
        int target;
        bool memoryPaused;

        lock (_sync)
            (target, memoryPaused) = (_target, _memoryPaused);

        AdmissionMetrics.RecordLimit(target, Maximum, memoryPaused);
    }

    void ApplyHostPressure(WorkerHostPressureSample sample)
    {
        lock (_sync)
        {
            _lastHostSample = sample;
            var memoryPaused = sample.MemoryLimitBytes > 0 &&
                               sample.AvailableMemoryBytes <= sample.MemoryLimitBytes / (_memoryPaused ? 10 : 20);

            if (memoryPaused)
            {
                if (!_memoryPaused)
                {
                    _memoryPaused = true;
                    _hostPressureActive = true;
                    _hostPressureStreak = 0;
                    _target = 0;
                    _hostReason = "host_memory_critical";
                    _hostAdjustedAt = clock.GetUtcNow();
                    AdmissionMetrics.Record("host_reduction");
                }

                return;
            }

            if (_memoryPaused)
            {
                _memoryPaused = false;
                _target = 1;
                _hostReason = "host_memory_recovery";
                _hostAdjustedAt = clock.GetUtcNow();
                _hostRecoveryAt = _hostAdjustedAt.AddSeconds(1);
                Dispatch();
                return;
            }

            var reason = sample.PressureReason;

            if (reason is not null)
            {
                if (++_hostPressureStreak < 2)
                    return;

                _hostPressureStreak = 0;
                var next = Math.Max(1, _target / 2);
                var hostReason = $"host_{reason}";

                if (_hostPressureActive && next == _target && _hostReason == hostReason)
                    return;

                _hostPressureActive = true;
                _target = next;
                _hostReason = hostReason;
                _hostAdjustedAt = clock.GetUtcNow();
                _hostRecoveryAt = _hostAdjustedAt.AddSeconds(1);
                Dispatch();
                AdmissionMetrics.Record("host_reduction");
                return;
            }

            _hostPressureStreak = 0;
            var now = clock.GetUtcNow();

            if ((!_hostPressureActive && _target >= Maximum) || now < _hostRecoveryAt)
                return;

            _hostPressureActive = false;

            if (_target < Maximum)
                _target++;

            _hostReason = "host_recovery";
            _hostAdjustedAt = now;
            _hostRecoveryAt = now.AddSeconds(1);
            Dispatch();
            AdmissionMetrics.Record("host_recovery");
        }
    }

    internal long PassStarted() => clock.GetTimestamp();

    internal bool ShouldYield(long started)
    {
        lock (_sync)
        {
            return _memoryPaused ||
                   (_priority.Count != 0 || _ordinary.Count != 0) &&
                   clock.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(100);
        }
    }

    internal ProjectionRunOptions LimitProcessing(ProjectionRunOptions processing)
    {
        lock (_sync)
        {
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

    bool TimeoutCorroborated()
    {
        WorkerHostPressureSample? sample;

        lock (_sync)
            sample = _lastHostSample;

        if (sample?.PressureReason is not { } reason)
            return false;

        ObserveHostPressure(sample.Value);
        return reason.Length != 0;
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

    internal void Align(Dictionary<string, PeerTarget> peers, bool joining)
    {
        lock (_sync)
        {
            foreach (var budget in _budgets.Values)
            {
                var found = peers.TryGetValue(budget.Name, out var peer);
                var target = Math.Min(budget.MaximumTarget, found ? peer.Target : 4);
                var lower = found && target < budget.Target;

                if (joining || lower && budget.LowerPeer && peer.Observed > budget.Observed)
                {
                    var initial = budget.Generation == 0 ? target : Math.Min(budget.Target, target);
                    budget.Target = joining ? initial : budget.Target - 1;
                    budget.Adjusted = clock.GetUtcNow();
                    budget.Reason = found ? "fleet" : "cold_start";
                    budget.Resume = budget.Adjusted.AddSeconds(2);
                }

                if (joining)
                    budget.Start = found ? target : null;

                if (found && !joining && peer.Observed < budget.Observed)
                    continue;

                budget.Observed = found ? peer.Observed : null;
                budget.LowerPeer = lower;
                budget.Fallback = !found;
            }
        }
    }

    internal async Task<Permit> EnterAsync(
        string[] dependencies,
        bool priority,
        CancellationToken ct,
        Func<bool>? wake = null
    )
    {
        while (true)
        {
            if (await TryEnterAsync(dependencies, priority, ct, wake).ConfigureAwait(false) is { } permit)
                return permit;

            await Task.Delay(TimeSpan.FromMilliseconds(10), clock, ct).ConfigureAwait(false);
        }
    }

    internal async Task<Permit?> TryEnterAsync(
        string[] dependencies,
        bool priority,
        CancellationToken ct,
        Func<bool>? wake = null
    )
    {
        ct.ThrowIfCancellationRequested();
        var started = clock.GetTimestamp();
        LinkedListNode<Waiter> node;
        string waitingFor;

        lock (_sync)
        {
            if (_priority.Count + _ordinary.Count >= MaximumQueuedWaiters)
                return null;

            var budgets = Array.ConvertAll(dependencies, GetBudget);
            node = (priority ? _priority : _ordinary).AddLast(new Waiter(budgets, wake));

            foreach (var budget in budgets)
            {
                budget.Waiting++;

                if (budget.Active >= budget.Target)
                    budget.Saturated ??= clock.GetUtcNow();
            }

            Dispatch();
            waitingFor = _active >= _target
                ? WorkerLimit
                : Array.Find(budgets, static budget => budget.Active >= budget.Target)?.Name ?? WorkerLimit;
        }

        if (node.Value.Ready.Task.IsCompleted)
            return await node.Value.Ready.Task.ConfigureAwait(false);

        AdmissionMetrics.Record("saturation");
        return await WaitAsync(node, waitingFor, started, ct).ConfigureAwait(false);
    }

    IScheduledRequestPermit? IScheduledRequestAdmission.TryEnterSchedule()
    {
        lock (_sync)
        {
            var budget = GetBudget(Operations);

            if (_hostPressureActive || _active >= _target || budget.Active >= budget.Target ||
                _priority.Count > 0 || _ordinary.Count > 0)
            {
                return null;
            }

            _active++;
            budget.Active++;
            return new Permit(this, [budget]);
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
            _budgets.Add(name, budget = new Budget(name, initial, maximum, clock.GetUtcNow(), reason));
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

    static LinkedListNode<Waiter>? Eligible(LinkedList<Waiter> queue)
    {
        for (var node = queue.First; node is not null; node = node.Next)
        {
            if (Array.TrueForAll(node.Value.Budgets, static b => b.Active < b.Target))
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
                budget.Active++;

            node.Value.Ready.SetResult(new Permit(this, node.Value.Budgets));
        }
    }

    void Release(Budget[] budgets)
    {
        lock (_sync)
        {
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

            var now = clock.GetUtcNow();

            if (pressure)
            {
                budget.Generation++;
                budget.Target = Math.Max(1, budget.Target / 2);
                budget.Reason = "capacity";
                budget.Resume = now.AddSeconds(2);
            }
            else if (budget.Target < budget.MaximumTarget && budget.Active >= budget.Target && budget.Waiting > 0 &&
                     budget.Saturated is { } since && now - since >= TimeSpan.FromSeconds(1) && now >= budget.Resume)
            {
                budget.Target++;
                budget.Reason = "recovery";
                budget.Resume = now.AddSeconds(1);
            }
            else
            {
                return;
            }

            budget.Adjusted = now;
            budget.Saturated = now;
        }

        AdmissionMetrics.Record(pressure ? "reduction" : "recovery");
    }

    sealed class Waiter(Budget[] budgets, Func<bool>? wake)
    {
        internal bool Promoted => wake?.Invoke() == true;
        internal Budget[] Budgets { get; } = budgets;
        internal TaskCompletionSource<Permit> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class Budget(string name, int target, int maximumTarget, DateTimeOffset now, string reason)
    {
        internal string Name { get; } = name;
        internal int Target = target;
        internal int MaximumTarget { get; } = maximumTarget;
        internal int Active;
        internal int Waiting;
        internal bool LowerPeer;
        internal bool Fallback;
        internal int? Start;
        internal DateTimeOffset? Observed;
        internal long Generation;
        internal string Reason = reason;
        internal DateTimeOffset? Saturated;
        internal DateTimeOffset Resume;
        internal DateTimeOffset Adjusted = now;
    }

    internal sealed class Permit(WorkerAdmission owner, Budget[] budgets) : IDisposable, IScheduledRequestPermit
    {
        readonly long[] _generations = Array.ConvertAll(budgets, static b => b.Generation);

        internal void Pressure(string name)
        {
            for (var i = 0; i < budgets.Length; i++)
            {
                if (budgets[i].Name == name)
                    owner.Feedback(budgets[i], _generations[i], true);
            }
        }

        internal void Fail(Exception error)
        {
            var dependencies = Array.ConvertAll(budgets, static b => b.Name);
            var handling = false;

            for (var cause = error; cause is not null; cause = cause.InnerException)
            {
                if (cause is OperationCanceledException or
                    ProcessorFailureException { CommitOutcomeUnknown: true } or
                    ProcessorFailureException { Error: not null })
                {
                    return;
                }

                if (cause is TimeoutException)
                {
                    _ = owner.TimeoutCorroborated();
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
            for (var i = 0; i < budgets.Length; i++)
                owner.Feedback(budgets[i], _generations[i], false);
        }

        void IScheduledRequestPermit.Succeed() => Succeed();

        void IScheduledRequestPermit.Fail(Exception error) => Fail(error);

        int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release(budgets);
        }
    }
}
