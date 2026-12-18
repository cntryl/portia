namespace Cntryl.Portia;

/// <summary>Tenant dispatch lookup storage stays bounded beyond the workload identity set.</summary>
public sealed class ActiveWorkloadRegistryTests
{
    /// <summary>Tenant lookup entries scale with tenants and registrations, not their product.</summary>
    [Fact]
    public void ShouldBoundDispatchLookupEntriesGivenManyActiveTenants()
    {
        // Arrange
        const int tenantCount = 64;
        const int registrationCount = 12;
        var registrations = Enumerable.Range(0, registrationCount)
            .Select(index => CreateWorkload($"tenant-workload-{index}", WorkloadScope.PerTenant)).ToArray();
        var registry = new ActiveWorkloadRegistry(registrations);
        var active = Enumerable.Range(0, tenantCount).Select(index =>
        {
            var tenant = new TenantId($"tenant-{index}");
            var identities = registrations
                .Select(registration => new WorkloadIdentity(registration.Name, tenant)).ToArray();
            return (Tenant: tenant, Identities: identities);
        }).ToArray();

        // Act
        foreach (var tenant in active)
            registry.TenantStarted(tenant.Tenant, tenant.Identities);

        var dispatchIndexEntries = registry.DispatchIndexEntryCount;
        var snapshot = registry.Snapshot();
        var resolved = active.SelectMany(static tenant => tenant.Identities)
            .Select(identity => registry.TryResolve(identity, out var workload) ? workload : null).ToArray();

        // Assert
        Assert.Equal(tenantCount + registrationCount, dispatchIndexEntries);
        Assert.Equal(tenantCount * registrationCount, snapshot.Count);
        Assert.All(resolved, workload => Assert.NotNull(workload));
        Assert.All(active.SelectMany(static tenant => tenant.Identities).Zip(resolved), pair =>
            Assert.Equal(pair.First.Name, pair.Second!.Name));
    }

    /// <summary>Tenant membership enables only its declared registrations and stops resolving after removal.</summary>
    [Fact]
    public void ShouldResolveOnlyActiveTenantWorkloadsGivenTenantRemoval()
    {
        // Arrange
        var tenant = new TenantId("active");
        var otherTenant = new TenantId("inactive");
        var global = CreateWorkload("global-workload", WorkloadScope.Global);
        var perTenant = CreateWorkload("tenant-workload", WorkloadScope.PerTenant);
        var registry = new ActiveWorkloadRegistry([global, perTenant]);
        var identity = new WorkloadIdentity(perTenant.Name, tenant);
        var unknown = new WorkloadIdentity("missing-workload", tenant);
        var other = new WorkloadIdentity(perTenant.Name, otherTenant);
        var globalIdentity = new WorkloadIdentity(global.Name);
        var identities = new[] { identity };

        // Act
        var globalResolved = registry.TryResolve(globalIdentity, out var resolvedGlobal);
        var inactiveResolved = registry.TryResolve(identity, out _);
        registry.TenantStarted(tenant, identities);
        var activeResolved = registry.TryResolve(identity, out var resolvedTenant);
        var unknownResolved = registry.TryResolve(unknown, out _);
        var otherTenantResolved = registry.TryResolve(other, out _);
        registry.TenantStopped(tenant);
        var removedResolved = registry.TryResolve(identity, out _);

        // Assert
        Assert.True(globalResolved);
        Assert.Same(global, resolvedGlobal);
        Assert.False(inactiveResolved);
        Assert.True(activeResolved);
        Assert.Same(perTenant, resolvedTenant);
        Assert.False(unknownResolved);
        Assert.False(otherTenantResolved);
        Assert.False(removedResolved);
        Assert.Collection(registry.Snapshot(), snapshotIdentity => Assert.Equal(globalIdentity, snapshotIdentity));
    }

    static CoordinatedWorkload CreateWorkload(string name, WorkloadScope scope) =>
        new(name, scope, static (_, _) => Task.CompletedTask);
}
