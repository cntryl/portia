namespace Cntryl.Portia;

/// <summary>Bounds one process-local read cache.</summary>
public sealed class LocalReadCacheOptions
{
    /// <summary>Sets the limits and the absolute lifetime of loaded values.</summary>
    /// <param name="sizeLimit">Maximum number of retained values.</param>
    /// <param name="pendingLimit">Separate limit for tracked keys, concurrent loads, overflow loads, and additional shared waiters.</param>
    /// <param name="maximumAge">Maximum age from load start. Zero shares only in-flight loads.</param>
    public LocalReadCacheOptions(int sizeLimit, int pendingLimit, TimeSpan maximumAge)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pendingLimit);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumAge, TimeSpan.Zero);
        SizeLimit = sizeLimit;
        PendingLimit = pendingLimit;
        MaximumAge = maximumAge;
    }

    /// <summary>Gets the maximum number of retained values.</summary>
    public int SizeLimit { get; }

    /// <summary>Gets the maximum tracked keys and concurrent loads, and the bound for overflow loads and shared waiters.</summary>
    public int PendingLimit { get; }

    /// <summary>Gets the maximum age from load start. Zero shares only in-flight loads.</summary>
    public TimeSpan MaximumAge { get; }
}
