namespace Cntryl.Portia;

/// <summary>Finds the workloads that read a stream without comparing it with every registration.</summary>
sealed class WorkloadStreamIndex
{
    // A null realm holds the per-tenant workloads, and a null area the workloads that read a whole realm.
    readonly Dictionary<(string? Realm, string? Area), List<Reader>> _readers = [];
    readonly Dictionary<string, string> _globalRealms = [with(StringComparer.Ordinal)];

    internal WorkloadStreamIndex(IEnumerable<CoordinatedWorkload> workloads)
    {
        foreach (var workload in workloads)
        {
            if (workload.Source is not { } source)
                continue;

            if (!source.IsTenantTemplate)
                _globalRealms[workload.Name] = source.Realm;

            var key = (source.IsTenantTemplate ? null : source.Realm, source.Area);

            if (!_readers.TryGetValue(key, out var readers))
                _readers[key] = readers = [];

            readers.Add(new Reader(workload.Name, source.Resource, source.IsTenantTemplate));
        }
    }

    internal string? Realm(WorkloadIdentity identity) =>
        identity.Tenant is { } tenant ? tenant.Value : _globalRealms.GetValueOrDefault(identity.Name);

    internal IEnumerable<WorkloadIdentity> Match(EventStreamAddress stream)
    {
        foreach (var key in new (string?, string?)[] { (null, stream.Area), (null, null), (stream.Realm, stream.Area), (stream.Realm, null) })
        {
            if (!_readers.TryGetValue(key, out var readers))
                continue;

            foreach (var reader in readers)
            {
                if (reader.Resource is null || string.Equals(reader.Resource, stream.Resource, StringComparison.Ordinal))
                    yield return new WorkloadIdentity(reader.Name, reader.PerTenant ? new TenantId(stream.Realm) : null);
            }
        }
    }

    readonly record struct Reader(string Name, string? Resource, bool PerTenant);
}
