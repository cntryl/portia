namespace Cntryl.Portia;

/// <summary>A local read cache rejected a miss because its configured load and waiter capacity was full.</summary>
public sealed class LocalReadCacheCapacityException : InvalidOperationException
{
    internal LocalReadCacheCapacityException(string cacheName)
        : base($"Local read cache '{cacheName}' has reached its pending-load capacity.")
    {
        CacheName = cacheName;
    }

    /// <summary>Gets the configured cache name that reached capacity.</summary>
    public string CacheName { get; }
}
