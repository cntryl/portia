namespace Cntryl.Portia;

// One assignment's use of its worker's dispatch slots. A step that has to wait gives its slot back, so it
// holds up only the work in its own shard that needs the same dependencies.
sealed class DispatchTurn(WorkerAdmission admission, IEnumerable<string> dependencies)
{
    // Preparations hold tasks and scopes while they wait for each other. Steps that wait for admission are bounded
    // by its queue.
    const int PreparingLimit = 64;

    readonly Lock _sync = new();
    PassGate? _gate;
    Action? _changed;
    bool _left;
    bool _preparing;
    bool _waiting;

    internal string Lane { get; } = string.Join('\0', dependencies.Order(StringComparer.Ordinal));

    /// <summary>Whether the step is queued for admission.</summary>
    internal bool Waiting
    {
        get
        {
            lock (_sync)
                return _waiting;
        }
    }

    /// <summary>Whether the step is queued because the whole worker is full, so no other work could start either.</summary>
    internal bool WorkerFull => Waiting && admission.IsFull;

    /// <summary>Signals once the worker has capacity again, whether or not this step gets it.</summary>
    internal void WhenNotFull(Action changed) => admission.WhenNotFull(changed);

    internal void StopWatchingCapacity(Action changed) => admission.StopWatchingCapacity(changed);

    internal void Begin(PassGate gate, Action changed)
    {
        lock (_sync)
            (_gate, _changed, _left, _waiting) = (gate, changed, false, false);
    }

    internal void End()
    {
        lock (_sync)
        {
            StopPreparing();

            if (!_left)
                _gate!.Exit();

            (_gate, _changed, _waiting) = (null, null, false);
        }
    }

    internal async Task<T> WaitAsync<T>(Task<T> admitted)
    {
        if (admitted.IsCompleted)
            return await admitted.ConfigureAwait(false);

        SetWaiting(true);

        try
        {
            return await admitted.ConfigureAwait(false);
        }
        finally
        {
            SetWaiting(false);
        }
    }

    /// <summary>Gives the slot back for schema preparation, unless too many steps are preparing already.</summary>
    internal bool TryPrepare()
    {
        lock (_sync)
        {
            if (_gate is null || _preparing)
                return true;

            if (!_gate.TryBeginPreparation(PreparingLimit))
                return false;

            _preparing = true;
            Leave();
            return true;
        }
    }

    /// <summary>The preparation is over, so another one can begin while this step goes on.</summary>
    internal void EndPreparation()
    {
        lock (_sync)
            StopPreparing();
    }

    /// <summary>Gives the slot back for work that would keep others waiting. Work outside a shard has none.</summary>
    internal void Leave()
    {
        lock (_sync)
        {
            if (_gate is null || _left)
                return;

            _left = true;
            _gate.Leave();
        }
    }

    void SetWaiting(bool waiting)
    {
        Action? changed;

        lock (_sync)
        {
            if (_gate is null)
                return;

            _waiting = waiting;
            changed = _changed;
        }

        if (waiting)
            Leave();

        changed?.Invoke();
    }

    void StopPreparing()
    {
        if (!_preparing)
            return;

        _preparing = false;
        _gate!.EndPreparation();
    }
}
