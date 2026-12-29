namespace Cntryl.Portia;

/// <summary>
///     Bounds concurrent workload passes in one worker with two admission lanes. A pass woken by new
///     events, or continuing a full pass, is admitted before a backstop poll or retry, so idle polling
///     cannot delay work that has events waiting.
/// </summary>
sealed class PassGate
{
    readonly Lock _gate = new();
    readonly LinkedList<TaskCompletionSource> _woken = [];
    readonly LinkedList<TaskCompletionSource> _polls = [];
    int _maximum;
    int _active;
    readonly int[] _away = new int[3];

    internal PassGate(int permits)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(permits, 1);
        _maximum = permits;
    }

    /// <summary>Waits for a permit; every completed entry must be matched by one <see cref="Exit" />.</summary>
    internal Task EnterAsync(bool priority, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LinkedListNode<TaskCompletionSource> node;

        lock (_gate)
        {
            if (_active < _maximum && _woken.Count == 0 && (priority || _polls.Count == 0))
            {
                _active++;
                return Task.CompletedTask;
            }

            node = (priority ? _woken : _polls).AddLast(
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        return WaitAsync(node, ct);
    }

    internal void Exit()
    {
        lock (_gate)
        {
            _active--;
            Dispatch();
        }
    }

    /// <summary>The number of entries still waiting for a permit.</summary>
    internal int Waiting
    {
        get
        {
            lock (_gate)
                return _woken.Count + _polls.Count;
        }
    }

    /// <summary>
    ///     Gives a permit back while its holder is away, up to a limit on holders away for the same reason. The
    ///     holder then calls <see cref="Return" /> in place of <see cref="Exit" />.
    /// </summary>
    internal bool TryLeave(Away reason, int limit)
    {
        lock (_gate)
        {
            if (_away[(int)reason] >= limit)
                return false;

            _away[(int)reason]++;
            _active--;
            Dispatch();
            return true;
        }
    }

    /// <summary>Changes why a holder is away, up to the limit for the new reason.</summary>
    internal bool TryMove(Away from, Away to, int limit)
    {
        lock (_gate)
        {
            if (_away[(int)to] >= limit)
                return false;

            _away[(int)from]--;
            _away[(int)to]++;
            return true;
        }
    }

    internal void Return(Away reason)
    {
        lock (_gate)
            _away[(int)reason]--;
    }

    /// <summary>
    ///     Why a holder gave its permit back. Each reason has its own limit, because work that is away for one
    ///     reason can depend on work that is about to be away for another.
    /// </summary>
    internal enum Away
    {
        Running,
        Waiting,
        Preparing
    }

    internal void SetMaximum(int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);

        lock (_gate)
        {
            _maximum = maximum;
            Dispatch();
        }
    }

    void Dispatch()
    {
        while (_active < _maximum)
        {
            var next = Dequeue(_woken) ?? Dequeue(_polls);

            if (next is null)
                return;

            _active++;
            next.SetResult();
        }
    }

    async Task WaitAsync(LinkedListNode<TaskCompletionSource> node, CancellationToken ct)
    {
        await using var registration = ct.Register(() =>
        {
            lock (_gate)
            {
                // A waiter still queued gives up its place; one already granted keeps its permit.
                if (node.List is null)
                    return;

                node.List.Remove(node);
            }

            node.Value.TrySetCanceled(ct);
        }).ConfigureAwait(false);

        await node.Value.Task.ConfigureAwait(false);
    }

    static TaskCompletionSource? Dequeue(LinkedList<TaskCompletionSource> queue)
    {
        if (queue.First is not { } first)
            return null;

        queue.RemoveFirst();
        return first.Value;
    }
}
