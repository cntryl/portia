namespace Cntryl.Portia;

interface IAdmissionCoordinator
{
    WorkerAdmission Admission { set; }
}

readonly record struct PeerTarget(int Target, DateTimeOffset Observed);
sealed record CapacityClassifier(
    Func<Exception, IReadOnlyList<string>, string?> Classify, int? PoolSize = null, bool DuringHandling = false);

// All queues and counters belong to one worker. No waiter holds a subset of its dependencies.
sealed class WorkerAdmission(int maximum, TimeProvider clock, IEnumerable<CapacityClassifier>? classifiers = null)
{
    internal const string Events = "events";
    internal const string Projections = "projections";
    internal const string Operations = "operations";

    readonly CapacityClassifier[] _classifiers = [.. classifiers ?? []];
    readonly Lock _sync = new();
    readonly Dictionary<string, Budget> _budgets = [];
    readonly LinkedList<Waiter> _priority = [];
    readonly LinkedList<Waiter> _ordinary = [];
    int _active;
    int _streak;

    internal int Maximum => maximum;
    internal int? PoolLimit => _classifiers.Select(item => item.PoolSize).Where(size => size < maximum).Min();

    internal ProcessorAdmissionStatus[] Observe(string[] dependencies)
    {
        lock (_sync)
        {
            return Array.ConvertAll(dependencies, name =>
            {
                var b = GetBudget(name);
                return new ProcessorAdmissionStatus(name, b.Target, maximum, b.Active, b.Waiting, b.Adjusted,
                    b.Reason, b.Start, b.Observed, b.Fallback);
            });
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

    internal void Align(Dictionary<string, PeerTarget> peers, bool joining)
    {
        lock (_sync)
        {
            foreach (var budget in _budgets.Values)
            {
                var found = peers.TryGetValue(budget.Name, out var peer);
                var target = Math.Min(maximum, found ? peer.Target : 4);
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

    internal Task<Permit> EnterAsync(string[] dependencies, bool priority, CancellationToken ct, Func<bool>? wake = null)
    {
        ct.ThrowIfCancellationRequested();
        var started = clock.GetTimestamp();
        LinkedListNode<Waiter> node;

        lock (_sync)
        {
            var budgets = Array.ConvertAll(dependencies, GetBudget);
            node = (priority ? _priority : _ordinary).AddLast(new Waiter(budgets, wake));

            foreach (var budget in budgets)
            {
                budget.Waiting++;

                if (budget.Active >= budget.Target)
                    budget.Saturated ??= clock.GetUtcNow();
            }

            Dispatch();
        }

        if (node.Value.Ready.Task.IsCompleted)
            return node.Value.Ready.Task;

        AdmissionMetrics.Record("saturation");
        return WaitAsync(node, started, ct);
    }

    Budget GetBudget(string name)
    {
        if (!_budgets.TryGetValue(name, out var budget))
            _budgets.Add(name, budget = new Budget(name, Math.Min(4, maximum), clock.GetUtcNow()));

        return budget;
    }

    async Task<Permit> WaitAsync(LinkedListNode<Waiter> node, long started, CancellationToken ct)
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
        AdmissionMetrics.Record("delay", clock.GetElapsedTime(started).TotalSeconds);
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
        if (_active >= maximum)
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

        while (_active < maximum)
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
            else if (budget.Target < maximum && budget.Active >= budget.Target && budget.Waiting > 0 &&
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

    internal sealed class Budget(string name, int target, DateTimeOffset now)
    {
        internal string Name { get; } = name;
        internal int Target = target;
        internal int Active;
        internal int Waiting;
        internal bool LowerPeer;
        internal bool Fallback;
        internal int? Start;
        internal DateTimeOffset? Observed;
        internal long Generation;
        internal string Reason = "cold_start";
        internal DateTimeOffset? Saturated;
        internal DateTimeOffset Resume;
        internal DateTimeOffset Adjusted = now;
    }

    internal sealed class Permit(WorkerAdmission owner, Budget[] budgets) : IDisposable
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

                    if (classifier.Classify(cause, dependencies) is { } name)
                    {
                        Pressure(name);
                        return;
                    }
                }
            }
        }

        internal void Succeed()
        {
            for (var i = 0; i < budgets.Length; i++)
                owner.Feedback(budgets[i], _generations[i], false);
        }

        int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release(budgets);
        }
    }
}
