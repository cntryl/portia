namespace Cntryl.Portia;

/// <summary>Worker-wide limits shared by every hosted projector and reactor in one process.</summary>
public sealed class PortiaWorkerOptions
{
    /// <summary>
    ///     Gets or sets the most workload passes this worker runs at once; defaults to 64. A pass reads its
    ///     source and checkpoint and commits its batches. Waiting for a wakeup, a retry delay, or a repair
    ///     holds no permit, so the limit bounds broker traffic without bounding how many workloads are owned.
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
