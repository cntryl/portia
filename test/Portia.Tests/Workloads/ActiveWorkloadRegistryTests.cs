namespace Cntryl.Portia;

/// <summary>Tenant dispatch lookup storage stays bounded beyond the workload identity set.</summary>
public sealed class ActiveWorkloadRegistryTests
{
    /// <summary>Retains a compact membership snapshot, given one thousand tenants and 473 processors.</summary>
    [Fact]
    public void ShouldKeepSnapshotAllocationCompactGivenLargeTenantFleet()
    {
        // Arrange
        const int tenantCount = 1_000;
        const int registrationCount = 473;
        var registrations = Enumerable.Range(0, registrationCount)
            .Select(index => CreateWorkload($"processor-{index}", WorkloadScope.PerTenant)).ToArray();
        var registry = new ActiveWorkloadRegistry(registrations);
        var tenants = Enumerable.Range(0, tenantCount).Select(i => new TenantId($"tenant-{i}")).ToArray();
        var before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        foreach (var tenant in tenants)
            registry.TenantStarted(tenant);

        var snapshot = registry.Snapshot();

        // Assert
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(tenantCount * registrationCount, snapshot.Count);
        // Dictionary growth varies with the host's processor count. Even 512 bytes per tenant
        // leaves no room for a 473-element identity array, let alone its objects.
        Assert.InRange(allocated, 0, tenantCount * 512L);
    }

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
        var active = Enumerable.Range(0, tenantCount)
            .Select(index => new TenantId($"tenant-{index}")).ToArray();

        // Act
        foreach (var tenant in active)
            registry.TenantStarted(tenant);

        var dispatchIndexEntries = registry.DispatchIndexEntryCount;
        var snapshot = registry.Snapshot();
        var resolved = active.SelectMany(tenant => registrations
                .Select(registration => new WorkloadIdentity(registration.Name, tenant)))
            .Select(identity => registry.TryResolve(identity, out var workload) ? workload : null).ToArray();

        // Assert
        Assert.Equal(tenantCount + registrationCount, dispatchIndexEntries);
        Assert.Equal(tenantCount * registrationCount, snapshot.Count);
        Assert.All(resolved, workload => Assert.NotNull(workload));
        Assert.Equal(Enumerable.Repeat(registrations, tenantCount).SelectMany(static group => group), resolved);
    }

    /// <summary>Full enumeration by a local coordinator reuses the unaffected tenant groups.</summary>
    [Fact]
    public void ShouldReuseExistingIdentitiesGivenAnotherTenantStarts()
    {
        // Arrange
        var registry = new ActiveWorkloadRegistry([CreateWorkload("processor", WorkloadScope.PerTenant)]);
        registry.TenantStarted(new TenantId("first"));
        var first = registry.Snapshot().Single();

        // Act
        registry.TenantStarted(new TenantId("second"));
        var next = registry.Snapshot().Single(item => item.Tenant == first.Tenant);

        // Assert
        Assert.Same(first, next);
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
        // Act
        var globalResolved = registry.TryResolve(globalIdentity, out var resolvedGlobal);
        var inactiveResolved = registry.TryResolve(identity, out _);
        registry.TenantStarted(tenant);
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

    /// <summary>Preserves published membership, given a tenant removal.</summary>
    [Fact]
    public void ShouldKeepPublishedSnapshotStableGivenTenantRemoval()
    {
        // Arrange
        var tenant = new TenantId("active");
        var workload = CreateWorkload("tenant-workload", WorkloadScope.PerTenant);
        var registry = new ActiveWorkloadRegistry([workload]);
        registry.TenantStarted(tenant);
        var published = registry.Snapshot();

        // Act
        registry.TenantStopped(tenant);
        var updated = registry.Snapshot();

        // Assert
        Assert.Equal([new WorkloadIdentity(workload.Name, tenant)], published);
        Assert.Empty(updated);
    }

    static CoordinatedWorkload CreateWorkload(string name, WorkloadScope scope) =>
        new(name, scope, static (_, _) => Task.CompletedTask);
}
