namespace Cntryl.Portia;

/// <summary>Worker-wide limits shared by hosted projectors, reactors, and bootstrap handlers.</summary>
public sealed class PortiaWorkerOptions
{
    /// <summary>
    ///     Gets or sets the concurrent worker limit for bootstrap attempts, processor passes, and journal acquisition
    ///     attempts. The default is 64. Waiting for a wakeup, retry, or repair holds no permit.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than one.</exception>
    public int MaxConcurrentPasses
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = 64;
}
