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
