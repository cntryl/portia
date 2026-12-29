namespace Cntryl.Portia;

// One assignment's use of its worker's dispatch slots. A step that has to wait gives its slot back, so it
// holds up only the work in its own shard that needs the same dependencies.
sealed class DispatchTurn(WorkerAdmission admission, IEnumerable<string> dependencies)
{
    // Steps that wait without a slot still hold tasks and scopes, so the worker bounds them.
    const int WaitingLimit = 128;
    const int PreparingLimit = 64;

    readonly Lock _sync = new();
    PassGate? _gate;
    Action? _changed;
    bool _left;
    bool _waiting;

    internal string Lane { get; } = string.Join('\n', dependencies.Order(StringComparer.Ordinal));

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

    internal void Begin(PassGate gate, Action changed)
    {
        lock (_sync)
            (_gate, _changed, _left, _waiting) = (gate, changed, false, false);
    }

    internal void End()
    {
        lock (_sync)
        {
            if (_left)
                _gate!.Return();
            else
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
    internal bool TryPrepare() => TryLeave(PreparingLimit);

    /// <summary>Gives the slot back for work that is taking too long to keep others waiting.</summary>
    internal void Leave() => _ = TryLeave(int.MaxValue);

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
            _ = TryLeave(WaitingLimit);

        changed?.Invoke();
    }

    // Work that runs outside a shard has no slot to give back.
    bool TryLeave(int limit)
    {
        lock (_sync)
        {
            if (_gate is null || _left)
                return true;

            return _left = _gate.TryLeave(limit);
        }
    }
}
