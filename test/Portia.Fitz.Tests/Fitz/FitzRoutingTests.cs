namespace Cntryl.Portia;

/// <summary>
///     Covers the segment rule that keeps a caller-supplied wildcard value from reshaping a wire
///     route. The realm is most often a tenant, so the rule also has to keep two tenants from
///     producing routes that are distinguishable to the broker but identical to a reader.
/// </summary>
public sealed class FitzRoutingTests
{
    static readonly RequestTransportCatalog Catalog = new([
        new RequestTransportRegistration(typeof(RoutingProbe), [RequestTransportId.Callable],
            new RequestRouteAttribute("*", "routing", "probe", "run"),
            new DiscriminatorAttribute("test.routing.probe"))
    ]);

    static readonly RequestTransportCatalog TenantCatalog = new([
        new RequestTransportRegistration(typeof(TenantRoutingProbe), [RequestTransportId.Queue],
            new RequestRouteAttribute("*", "routing", "probe", "run"),
            new DiscriminatorAttribute("test.routing.tenant"))
    ]);

    /// <summary>The request's target tenant supplies the queue realm.</summary>
    [Fact]
    public void ShouldResolveQueueRealmGivenTenantWithoutOverride()
    {
        // Arrange
        var request = new TenantRoutingProbe(new TenantId("tenant-a"));

        // Act
        var route = FitzRouting.ResolveQueueRoute(TenantCatalog, request, RequestRouteValues.None);

        // Assert
        Assert.Equal("queue://tenant-a/routing/probe", route);
    }

    /// <summary>Explicit segment values cannot change the request's resolved route.</summary>
    [Theory]
    [InlineData("tenant-b", "routing")]
    [InlineData("tenant-a", "elsewhere")]
    public void ShouldRejectQueueRouteGivenConflictingOverride(string realm, string area)
    {
        // Arrange
        var request = new TenantRoutingProbe(new TenantId("tenant-a"));
        var values = new RequestRouteValues(realm, area);

        // Act
        var error = Record.Exception(() => FitzRouting.ResolveQueueRoute(TenantCatalog, request, values));

        // Assert
        Assert.Contains("does not match", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    /// <summary>An ordinary ASCII realm resolves into the wire route unchanged.</summary>
    [Fact]
    public void ShouldResolveWildcardRealmGivenSuppliedRouteValues()
    {
        // Arrange
        // Act
        var route = FitzRouting.ResolveRpcRoute(Catalog, new RoutingProbe(),
            new RequestRouteValues("tenant-a"));

        // Assert
        Assert.Equal("rpc://tenant-a/routing/probe/run", route);
    }

    /// <summary>
    ///     A Cyrillic "а" is a letter, so a Unicode-aware letter test accepts it and yields a route
    ///     that reads as <c>tenant-a</c> while addressing something else. Segments are ASCII.
    /// </summary>
    [Theory]
    [InlineData("tenant-а")]
    [InlineData("тenant-a")]
    [InlineData("tenant-٠")]
    public void ShouldRejectRouteGivenNonAsciiSegment(string realm)
    {
        // Arrange
        // Act
        var thrown = Record.Exception(() =>
            FitzRouting.ResolveRpcRoute(Catalog, new RoutingProbe(), new RequestRouteValues(realm)));

        // Assert
        var exception = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains("unsupported characters", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>An unbounded segment is still a segment; the wire route has to stay addressable.</summary>
    [Fact]
    public void ShouldRejectRouteGivenSegmentLongerThanSupportedLength()
    {
        // Arrange
        // Act
        var thrown = Record.Exception(() =>
            FitzRouting.ResolveRpcRoute(Catalog, new RoutingProbe(),
                new RequestRouteValues(new string('a', 256))));

        // Assert
        var exception = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains("too long", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Queue reservations must match the contract's declared route and tenant.</summary>
    [Theory]
    [InlineData("queue://tenant-a/routing/probe", true)]
    [InlineData("queue://tenant-b/routing/probe", false)]
    [InlineData("queue://tenant-a/other/probe", false)]
    [InlineData("queue://tenant-a/routing/*", false)]
    public void ShouldValidateQueueDeliveryGivenConcreteTenantRoute(string route, bool expected)
    {
        // Arrange
        var request = new TenantRoutingProbe(new TenantId("tenant-a"));
        var declared = new RequestRouteAttribute("*", "routing", "probe", "run");

        // Act
        var matches = FitzRouting.MatchesQueueDelivery(declared, route, request);

        // Assert
        Assert.Equal(expected, matches);
    }

    /// <summary>An RPC delivery matches the received request's concrete tenant and declared segments.</summary>
    [Theory]
    [InlineData("rpc://tenant-a/routing/probe/run", true)]
    [InlineData("rpc://tenant-b/routing/probe/run", false)]
    [InlineData("rpc://tenant-a/routing/probe/list", false)]
    [InlineData("rpc://tenant-a/routing/probe", false)]
    public void ShouldValidateRpcDeliveryGivenConcreteRoute(string route, bool expected)
    {
        // Arrange
        var request = new TenantRoutingProbe(new TenantId("tenant-a"));
        var declared = new RequestRouteAttribute("*", "routing", "probe", "run");

        // Act
        var matches = FitzRouting.MatchesRpcDelivery(declared, route, request);

        // Assert
        Assert.Equal(expected, matches);
    }

    /// <summary>A notice delivery matches its three declared route segments and tenant.</summary>
    [Theory]
    [InlineData("notice://tenant-a/routing/probe", true)]
    [InlineData("notice://tenant-b/routing/probe", false)]
    [InlineData("notice://tenant-a/routing/other", false)]
    [InlineData("notice://tenant-a/routing/probe/run", false)]
    public void ShouldValidateNoticeDeliveryGivenConcreteRoute(string route, bool expected)
    {
        // Arrange
        var request = new TenantRoutingProbe(new TenantId("tenant-a"));
        var declared = new RequestRouteAttribute("*", "routing", "probe", "run");

        // Act
        var matches = FitzRouting.MatchesNoticeDelivery(declared, route, request);

        // Assert
        Assert.Equal(expected, matches);
    }

    /// <summary>The actual request type equals the one selected for the worker.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldMatchExactRpcContractGivenRelatedRequest(bool exact)
    {
        // Arrange
        var request = exact ? new ContractProbe() : new DerivedContractProbe();

        // Act
        var matches = FitzRpcRequestServer.IsSelectedContract<ContractProbe>(request);

        // Assert
        Assert.Equal(exact, matches);
    }

    record ContractProbe : IRequest;

    sealed record DerivedContractProbe : ContractProbe;

    sealed record TenantRoutingProbe(TenantId Tenant) : IRequest, ITenantRequest;
}
