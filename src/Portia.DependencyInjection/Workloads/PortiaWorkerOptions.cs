namespace Cntryl.Portia;

/// <summary>Worker-wide limits shared by hosted projectors, reactors, and bootstrap handlers.</summary>
public sealed class PortiaWorkerOptions
{
    int _maxConcurrentPasses = 64;
    bool _configured;
    /// <summary>
    ///     Gets or sets the concurrent worker limit for bootstrap attempts, processor passes, and journal acquisition
    ///     attempts. Unless configured, a worker derives its ceiling from host resources, up to 64.
    ///     Waiting for a wakeup, retry, or repair holds no permit.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than one.</exception>
    public int MaxConcurrentPasses
    {
        get => _maxConcurrentPasses;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxConcurrentPasses = value;
            _configured = true;
        }
    }

    internal bool HasExplicitMaxConcurrentPasses => _configured;

    /// <summary>Gets or sets how long an active operation can show no progress before status flags it.</summary>
    public TimeSpan StallThreshold
    {
        get => _stallThreshold;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            _stallThreshold = value;
        }
    }

    TimeSpan _stallThreshold = TimeSpan.FromSeconds(30);
}
