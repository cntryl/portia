namespace Cntryl.Portia;

/// <summary>One immutable membership snapshot of an owned workload partition.</summary>
public sealed class WorkloadPartition
{
    readonly Func<WorkloadIdentity, bool> _contains;

    /// <summary>Creates a snapshot with an indexed membership check and lazily enumerable keys.</summary>
    /// <param name="keys">The distinct keys in this snapshot. Enumeration may be lazy.</param>
    /// <param name="contains">Tests membership in the same immutable set as <paramref name="keys" />.</param>
    public WorkloadPartition(IEnumerable<WorkloadIdentity> keys, Func<WorkloadIdentity, bool> contains)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(contains);
        Keys = keys;
        _contains = contains;
    }

    /// <summary>Gets the workload keys without expanding them up front.</summary>
    public IEnumerable<WorkloadIdentity> Keys { get; }

    /// <summary>Tests whether the specified key belongs to this snapshot.</summary>
    /// <param name="identity">The workload key to find.</param>
    /// <returns>Whether this snapshot contains the key.</returns>
    public bool Contains(WorkloadIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return _contains(identity);
    }
}
