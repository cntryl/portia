using System.Collections;

namespace Cntryl.Portia;

/// <summary>A stable membership snapshot that shares identity arrays owned by active tenant callbacks.</summary>
sealed class WorkloadIdentitySnapshot(
    WorkloadIdentity[] global,
    WorkloadIdentity[][] tenants) : IReadOnlyCollection<WorkloadIdentity>
{
    readonly WorkloadIdentity[] _global = global;
    readonly WorkloadIdentity[][] _tenants = tenants;
    readonly int _count = ComputeCount(global, tenants);

    public int Count => _count;

    public IEnumerator<WorkloadIdentity> GetEnumerator() => Enumerate().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    IEnumerable<WorkloadIdentity> Enumerate()
    {
        foreach (var identity in _global)
            yield return identity;

        foreach (var tenant in _tenants)
        {
            foreach (var identity in tenant)
                yield return identity;
        }
    }

    static int ComputeCount(WorkloadIdentity[] global, WorkloadIdentity[][] tenants)
    {
        var count = global.Length;

        foreach (var tenant in tenants)
            count += tenant.Length;

        return count;
    }
}
