using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;

namespace Cntryl.Portia;

/// <summary>Inspects a web host's request registrations and final Portia endpoint mappings.</summary>
public static class PortiaHttpRequestCatalogExtensions
{
    /// <summary>Creates a deterministic JSON inventory including all mapped Portia HTTP operations.</summary>
    /// <param name="app">The root endpoint route builder after routes have been mapped.</param>
    /// <returns>An independent snapshot for tests or tooling.</returns>
    /// <remarks>Includes internal requests and endpoints excluded from OpenAPI. No endpoint is mapped.</remarks>
    public static JsonObject CreatePortiaRequestCatalog(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var routes = app.DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(DescribeEndpoint)
            .OrderBy(route => route.Path, StringComparer.Ordinal)
            .ThenBy(route => route.Method, StringComparer.Ordinal)
            .ThenBy(route => route.Selector, StringComparer.Ordinal)
            .ThenBy(route => route.Case, StringComparer.Ordinal)
            .Distinct()
            .ToLookup(route => route.Request, route => route.ToJson());
        return PortiaRequestCatalogExtensions.CreateCatalog(app.ServiceProvider, routes);
    }

    static IEnumerable<RequestRoute> DescribeEndpoint(RouteEndpoint endpoint)
    {
        if (endpoint.Metadata.GetMetadata<PortiaOpenApiOperation>() is not { } operation ||
            endpoint.Metadata.GetMetadata<IHttpMethodMetadata>() is not { } methods)
        {
            yield break;
        }


        foreach (var method in methods.HttpMethods)
        {
            if (endpoint.Metadata.GetMetadata<PortiaPutBodyOperation>() is { } body)
            {
                foreach (var item in body.Cases)
                {
                    yield return new RequestRoute(item.RequestType, endpoint.RoutePattern.RawText, method, body.Selector,
                        item.Value);
                }
            }
            else if (operation.RequestType is { } request)
            {
                yield return new RequestRoute(request, endpoint.RoutePattern.RawText, method, null, null);
            }
        }
    }

    sealed record RequestRoute(Type Request, string? Path, string Method, string? Selector, string? Case)
    {
        internal JsonObject ToJson() => new()
        {
            ["path"] = Path,
            ["method"] = Method,
            ["selector"] = Selector,
            ["case"] = Case
        };
    }
}
