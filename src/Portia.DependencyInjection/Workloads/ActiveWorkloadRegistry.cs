using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Portia;

sealed record CoordinatedWorkload(
    string Name,
    WorkloadScope Scope,
    Func<WorkloadIdentity, CancellationToken, Task> Run,
    Func<WorkloadIdentity, Action, WorkloadOwnership, ShardDispatch.Assignment>? Assign = null,
    EventStreamPattern? Source = null,
    bool Announced = false);

/// <summary>Resolves active workload identities without storing a dispatch entry for each tenant workload.</summary>
sealed class ActiveWorkloadRegistry
{
    readonly ConcurrentDictionary<TenantId, WorkloadIdentitySnapshot.TenantGroup> _activeTenants = new();
    readonly WorkloadIdentity[] _globalIdentities;
    readonly string[] _perTenantNames;
    readonly HashSet<string> _perTenantNameIndex;
    readonly Dictionary<string, CoordinatedWorkload> _registrations;
    readonly Lock _snapshotGate = new();
    long _version;
    (long Version, WorkloadIdentitySnapshot Items)? _snapshot;

    public ActiveWorkloadRegistry(CoordinatedWorkload[] declared)
    {
        _registrations = declared.ToDictionary(static item => item.Name, StringComparer.Ordinal);
        _globalIdentities = declared.Where(static item => item.Scope == WorkloadScope.Global)
            .Select(static item => new WorkloadIdentity(item.Name)).ToArray();
        _perTenantNames = declared.Where(static item => item.Scope == WorkloadScope.PerTenant)
            .Select(static item => item.Name).ToArray();
        _perTenantNameIndex = new HashSet<string>(_perTenantNames, StringComparer.Ordinal);
    }

    /// <summary>Counts retained dispatch lookup entries: one per declaration plus one per active tenant.</summary>
    internal int DispatchIndexEntryCount => _registrations.Count + _activeTenants.Count;

    public IReadOnlyCollection<WorkloadIdentity> Snapshot()
    {
        lock (_snapshotGate)
        {
            if (_snapshot is { } cached && cached.Version == _version)
                return cached.Items;

            WorkloadIdentitySnapshot built = new(_globalIdentities, _perTenantNames, _perTenantNameIndex,
                [.. _activeTenants.Values]);
            _snapshot = (_version, built);
            return built;
        }
    }

    public void TenantStarted(TenantId tenant)
    {
        lock (_snapshotGate)
        {
            if (_activeTenants.TryAdd(tenant, new WorkloadIdentitySnapshot.TenantGroup(tenant)))
                _version++;
        }
    }

    public void TenantStopped(TenantId tenant)
    {
        lock (_snapshotGate)
        {
            if (_activeTenants.TryRemove(tenant, out _))
                _version++;
        }
    }

    /// <summary>Whether a worker reports the workload as outstanding from the moment it owns it.</summary>
    internal bool IsAnnounced(WorkloadIdentity identity) =>
        _registrations.TryGetValue(identity.Name, out var registration) && registration.Announced;

    internal bool HasAnnounced => _registrations.Values.Any(static item => item.Announced);

    public bool TryResolve(
        WorkloadIdentity identity,
        [NotNullWhen(true)] out CoordinatedWorkload? registration
    )
    {
        if (!_registrations.TryGetValue(identity.Name, out registration))
            return false;

        if (identity.Tenant is { } tenant)
            return registration.Scope == WorkloadScope.PerTenant && _activeTenants.ContainsKey(tenant);

        return registration.Scope == WorkloadScope.Global;
    }
}
