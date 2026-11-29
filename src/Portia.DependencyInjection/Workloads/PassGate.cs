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
    int _available;

    internal PassGate(int permits)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(permits, 1);
        _available = permits;
    }

    /// <summary>Waits for a permit; every completed entry must be matched by one <see cref="Exit" />.</summary>
    internal Task EnterAsync(bool priority, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LinkedListNode<TaskCompletionSource> node;

        lock (_gate)
        {
            if (_available > 0 && _woken.Count == 0 && (priority || _polls.Count == 0))
            {
                _available--;
                return Task.CompletedTask;
            }

            node = (priority ? _woken : _polls).AddLast(
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        return WaitAsync(node, ct);
    }

    internal void Exit()
    {
        TaskCompletionSource? next;

        lock (_gate)
        {
            next = Dequeue(_woken) ?? Dequeue(_polls);

            if (next is null)
            {
                _available++;
                return;
            }
        }

        // The permit passes directly to the waiter, so _available is unchanged.
        next.SetResult();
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
