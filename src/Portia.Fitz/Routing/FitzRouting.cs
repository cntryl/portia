namespace Cntryl.Portia;

/// <summary>
///     Builds Fitz wire routes from a request's <see cref="RequestRouteAttribute" />, deciding per
///     Fitz domain which segments the wire route actually carries (RPC and schedule routes carry
///     all four segments; Fitz queue and notice routes carry only realm/area/resource — Portia's
///     route contract stays uniform, Fitz's domain-specific route shapes are this adapter's
///     concern, not the contract's).
/// </summary>
static class FitzRouting
{
    // A wildcard segment is usually the caller's tenant, so the rule has to do more than keep the
    // route parseable. char.IsLetterOrDigit is Unicode-aware and accepts confusables: a Cyrillic
    // "\u0430" would make tenant-a and tenant-\u0430 distinct routes that no reader can tell apart.
    // Segments are ASCII, and bounded, so a route stays both unambiguous and addressable.
    const int MaximumSegmentLength = 255;

    /// <summary>
    ///     Builds a 4-segment Fitz RPC route: <c>rpc://{realm}/{area}/{resource}/{operation}</c>.
    /// </summary>
    public static string ResolveRpcRoute(
        RequestTransportCatalog catalog,
        IRequestBase request,
        RequestRouteValues routeValues
    ) =>
        ResolveRoute(catalog.Require(request.GetType(), RequestTransportId.Callable).Route, "rpc", request, routeValues, true);

    /// <summary>
    ///     Builds the RPC worker registration pattern for a request type, straight off its declared
    ///     <see cref="RequestRouteAttribute" /> — unlike <see cref="ResolveRpcRoute" />, this needs no
    ///     <see cref="RequestRouteValues" />, since a worker registers against the pattern (wildcard
    ///     segments included, using the same <c>"*"</c> sentinel as the route declaration itself),
    ///     not one resolved call's concrete route.
    /// </summary>
    internal static string ResolveRpcWorkerPattern(RequestRouteAttribute route) =>
        $"rpc://{PatternSegment(route.Realm, nameof(route.Realm))}/{PatternSegment(route.Area, nameof(route.Area))}" +
        $"/{PatternSegment(route.Resource, nameof(route.Resource))}/{PatternSegment(route.Operation, nameof(route.Operation))}";

    static string PatternSegment(string declared, string segmentName) =>
        declared == RequestRouteAttribute.Wildcard ? declared : Segment(declared, null, segmentName);

    /// <summary>
    ///     Builds a 3-segment Fitz queue route: <c>queue://{realm}/{area}/{resource}</c>. The
    ///     request's declared operation, if any, is not part of a Fitz queue route.
    /// </summary>
    public static string ResolveQueueRoute(
        RequestTransportCatalog catalog,
        IRequestBase request,
        RequestRouteValues routeValues
    ) =>
        ResolveRoute(catalog.Require(request.GetType(), RequestTransportId.Queue).Route, "queue", request, routeValues, false);

    internal static bool MatchesRpcDelivery(RequestRouteAttribute declared, string route, IRequestBase request) =>
        MatchesDelivery(declared, route, request, "rpc://", includeOperation: true);

    internal static bool MatchesQueueDelivery(RequestRouteAttribute declared, string route, IRequest request) =>
        MatchesDelivery(declared, route, request, "queue://", includeOperation: false);

    internal static bool MatchesNoticeDelivery(RequestRouteAttribute declared, string route, IRequest request) =>
        MatchesDelivery(declared, route, request, "notice://", includeOperation: false);

    static bool MatchesDelivery(
        RequestRouteAttribute declared,
        string route,
        IRequestBase request,
        string prefix,
        bool includeOperation
    )
    {
        if (!route.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var segments = route[prefix.Length..].Split('/');
        return segments.Length == (includeOperation ? 4 : 3)
            && Matches(declared.Realm, segments[0])
            && Matches(declared.Area, segments[1])
            && Matches(declared.Resource, segments[2])
            && (!includeOperation || Matches(declared.Operation, segments[3]))
            && (request is not ITenantRequest tenant || segments[0] == tenant.Tenant.Value);

        static bool Matches(string pattern, string value) =>
            value.Length is > 0 and <= MaximumSegmentLength &&
            value.All(IsSegmentCharacter) && (pattern == RequestRouteAttribute.Wildcard || pattern == value);
    }

    /// <summary>
    ///     Builds a 3-segment Fitz notice route: <c>notice://{realm}/{area}/{resource}</c>. The
    ///     request's declared operation, if any, is not part of a Fitz notice route.
    /// </summary>
    public static string ResolveNoticeRoute(
        RequestRouteAttribute route,
        IRequestBase request,
        RequestRouteValues routeValues
    ) =>
        ResolveRoute(route, "notice", request, routeValues, false);

    /// <summary>
    ///     Builds a 4-segment Fitz schedule route: <c>schedule://{realm}/{area}/{resource}/{operation}</c>.
    /// </summary>
    public static string ResolveScheduleRoute(
        RequestRouteAttribute route,
        IRequestBase request,
        RequestRouteValues routeValues
    ) =>
        ResolveRoute(route, "schedule", request, routeValues, true);

    static string ResolveRoute(
        RequestRouteAttribute route,
        string scheme,
        IRequestBase request,
        RequestRouteValues routeValues,
        bool includeOperation
    )
    {
        var realm = routeValues.Realm;

        if (request is ITenantRequest tenantRequest)
        {
            var tenantRealm = tenantRequest.Tenant.Value
                              ?? throw new InvalidOperationException("A tenant request requires a tenant to resolve its route.");

            if (realm is not null && !string.Equals(realm, tenantRealm, StringComparison.Ordinal))
                throw new InvalidOperationException("The supplied route realm does not match the request's tenant.");

            realm = tenantRealm;
        }

        var resolved = $"{scheme}://{Segment(route.Realm, realm, nameof(route.Realm))}"
                       + $"/{Segment(route.Area, routeValues.Area, nameof(route.Area))}"
                       + $"/{Segment(route.Resource, routeValues.Resource, nameof(route.Resource))}";

        return includeOperation
            ? $"{resolved}/{Segment(route.Operation, routeValues.Operation, nameof(route.Operation))}"
            : resolved;
    }

    static string Segment(string declared, string? suppliedValue, string segmentName)
    {
        if (declared != RequestRouteAttribute.Wildcard && suppliedValue is not null &&
            !string.Equals(declared, suppliedValue, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The supplied route segment '{segmentName}' does not match its declaration.");
        }

        var value = declared != RequestRouteAttribute.Wildcard
            ? declared
            : suppliedValue ?? throw new InvalidOperationException(
                $"Route segment '{segmentName}' is wildcarded and was not supplied in {nameof(RequestRouteValues)}.");

        if (string.IsNullOrWhiteSpace(value) || !value.All(IsSegmentCharacter))
            throw new InvalidOperationException($"Route segment '{segmentName}' contains unsupported characters.");

        return value.Length <= MaximumSegmentLength
            ? value
            : throw new InvalidOperationException(
                $"Route segment '{segmentName}' is too long; the supported maximum is {MaximumSegmentLength} characters.");
    }

    static bool IsSegmentCharacter(char character) =>
        character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
            or '.' or '_' or '-' or '~';
}
