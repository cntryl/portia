namespace Cntryl.Portia;

/// <summary>Finding the workloads that read a stream.</summary>
public sealed class WorkloadStreamIndexTests
{
    static readonly WorkloadStreamIndex Index = new([
        Workload("tenant-area", WorkloadScope.PerTenant, EventStreamPattern.ForTenant("orders")),
        Workload("tenant-resource", WorkloadScope.PerTenant, EventStreamPattern.ForTenant("orders", "one")),
        Workload("tenant-realm", WorkloadScope.PerTenant, EventStreamPattern.ForTenant()),
        Workload("global-area", WorkloadScope.Global, EventStreamPattern.ForPattern("platform", "orders")),
        Workload("global-realm", WorkloadScope.Global, EventStreamPattern.ForPattern("platform")),
        Workload("unknown", WorkloadScope.Global, null)
    ]);

    /// <summary>Only workloads whose declared source contains the stream are named.</summary>
    [Theory]
    [InlineData("acme", "orders", "one", "tenant-area,tenant-resource,tenant-realm")]
    [InlineData("acme", "orders", "two", "tenant-area,tenant-realm")]
    [InlineData("acme", "billing", "one", "tenant-realm")]
    [InlineData("platform", "orders", "two", "global-area,global-realm")]
    [InlineData("platform", "billing", "one", "global-realm")]
    public void ShouldNameReadersGivenAStream(string realm, string area, string resource, string expected)
    {
        // Arrange
        var stream = new EventStreamAddress(realm, area, resource);
        var tenant = realm == "acme" ? new TenantId(realm) : (TenantId?)null;

        // Act
        var matches = Index.Match(stream).Where(identity => identity.Tenant == tenant).ToArray();

        // Assert
        Assert.Equal(expected.Split(',').Select(name => new WorkloadIdentity(name, tenant)).ToHashSet(), matches.ToHashSet());
    }

    /// <summary>A per-tenant workload reads its tenant's realm, and one without a declared source has none.</summary>
    [Theory]
    [InlineData("tenant-area", "acme", "acme")]
    [InlineData("global-area", null, "platform")]
    [InlineData("unknown", null, null)]
    public void ShouldFindRealmGivenAWorkload(string name, string? tenant, string? expected)
    {
        // Arrange
        var identity = new WorkloadIdentity(name, tenant is null ? null : new TenantId(tenant));

        // Act
        var realm = Index.Realm(identity);

        // Assert
        Assert.Equal(expected, realm);
    }

    static CoordinatedWorkload Workload(string name, WorkloadScope scope, EventStreamPattern? source) =>
        new(name, scope, static (_, _) => Task.CompletedTask, Source: source);
}
