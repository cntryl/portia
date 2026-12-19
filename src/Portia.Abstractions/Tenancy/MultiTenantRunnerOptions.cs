namespace Cntryl.Portia;

/// <summary>Controls tenant startup, tenant-directory recovery, and bounded cleanup.</summary>
public sealed class MultiTenantRunnerOptions
{
    /// <summary>
    ///     Gets or sets the base delay before restarting a failed workload or directory read. Tenant
    ///     workload exceptions use runner- and tenant-specific jittered exponential backoff, capped
    ///     at 30 seconds or the larger configured base interval.
    /// </summary>
    public TimeSpan RestartInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     Gets or sets the maximum number of tenant start callbacks whose synchronous initialization
    ///     may run at once. Defaults to the processor count, capped at eight.
    /// </summary>
    public int MaximumConcurrentStarts { get; set; } = HostResourceCapacity.MaximumConcurrentStarts(8);

    /// <summary>Gets or sets the shared cleanup grace period during host shutdown.</summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the total workload-and-callback cleanup budget for normal tenant removal.</summary>
    public TimeSpan TenantStopTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
