namespace Cntryl.Portia;

// Notification threads offer hints. Only the shard driver drains them and reads durable progress.
sealed class ShardWakeups(int capacity)
{
    readonly Lock _gate = new();
    readonly HashSet<WorkloadIdentity> _keys = [];
    readonly Queue<WorkloadIdentity> _ready = new();
    TaskCompletionSource _changed = NewSignal();
    bool _sweep;

    internal void Signal(WorkloadIdentity key)
    {
        lock (_gate)
        {
            if (_keys.Contains(key))
                return;

            if (_ready.Count == capacity)
            {
                _sweep = true;
            }
            else
            {
                _ = _keys.Add(key);
                _ready.Enqueue(key);
            }

            _ = _changed.TrySetResult();
        }
    }

    internal (WorkloadIdentity[] Keys, bool Sweep) Drain()
    {
        lock (_gate)
        {
            if (_ready.Count == 0 && !_sweep)
                return ([], false);

            var batch = (_ready.ToArray(), _sweep);
            _keys.Clear();
            _ready.Clear();
            _sweep = false;
            return batch;
        }
    }

    internal void Pulse()
    {
        lock (_gate)
            _ = _changed.TrySetResult();
    }

    // Read before inspecting queues and completed passes. A change after this point wakes the driver.
    internal Task ObserveChange()
    {
        lock (_gate)
        {
            if (_changed.Task.IsCompleted)
                _changed = NewSignal();

            return _changed.Task;
        }
    }

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
