using System.Collections;

namespace Cntryl.Portia;

/// <summary>Stable membership with one set of registration names shared across tenants.</summary>
sealed class WorkloadIdentitySnapshot(
    WorkloadIdentity[] global,
    string[] tenantWorkloadNames,
    IReadOnlySet<string> tenantWorkloadNameIndex,
    WorkloadIdentitySnapshot.TenantGroup[] tenants) : IReadOnlyCollection<WorkloadIdentity>
{
    // Sharded coordinators filter tenants before constructing any per-tenant identities.
    internal ReadOnlySpan<WorkloadIdentity> GlobalIdentities => global;
    internal IReadOnlySet<string> TenantWorkloadNames => tenantWorkloadNameIndex;
    internal ReadOnlySpan<TenantGroup> ActiveTenants => tenants;

    public int Count => checked(global.Length + tenantWorkloadNames.Length * tenants.Length);

    public IEnumerator<WorkloadIdentity> GetEnumerator()
    {
        foreach (var identity in global)
            yield return identity;

        foreach (var tenant in tenants)
        {
            foreach (var identity in tenant.Identities(tenantWorkloadNames))
                yield return identity;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // A local coordinator enumerates all workloads. Keep its unchanged tenant groups across
    // membership updates, without pinning identities for shards a Fitz worker has released.
    internal sealed class TenantGroup(TenantId id)
    {
        WorkloadIdentity[]? _identities;
        internal TenantId Id { get; } = id;

        internal WorkloadIdentity[] Identities(string[] names)
        {
            if (Volatile.Read(ref _identities) is { } cached)
                return cached;

            var created = new WorkloadIdentity[names.Length];

            for (var i = 0; i < names.Length; i++)
                created[i] = new WorkloadIdentity(names[i], Id);

            return Interlocked.CompareExchange(ref _identities, created, null) ?? created;
        }
    }
}
