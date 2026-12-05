using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;

namespace Cntryl.Portia;

/// <summary>Maps Portia MCP tools through ASP.NET Core Streamable HTTP.</summary>
public static class PortiaMcpEndpointRouteBuilderExtensions
{
    /// <summary>Maps the MCP endpoint for tools declared by the shared Portia application.</summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="pattern">The Streamable HTTP route prefix.</param>
    /// <returns>A builder for applying standard ASP.NET Core endpoint conventions.</returns>
    public static IEndpointConventionBuilder MapPortiaMcp(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/mcp"
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        if (endpoints.ServiceProvider.GetService<PortiaMcpHttpMarker>() is null)
        {
            throw new InvalidOperationException(
                "MapPortiaMcp requires AddMcpHttp() in the shared Portia application composition.");
        }

        _ = endpoints.ServiceProvider.GetRequiredService<IOptions<HttpServerTransportOptions>>().Value;

        if (!endpoints.ServiceProvider.GetServices<McpToolRegistration>().Any()
            && !endpoints.ServiceProvider.GetServices<McpResourceEntry>().Any()
            && !endpoints.ServiceProvider.GetServices<McpPromptEntry>().Any())
        {
            throw new InvalidOperationException(
                "MapPortiaMcp requires at least one MCP declaration.");
        }

        var maximum = endpoints.ServiceProvider.GetService<IOptions<PortiaHttpOptions>>()?.Value.MaxJsonBodyBytes
                      ?? PortiaHttpOptions.DefaultMaxJsonBodyBytes;

        if (maximum <= 0)
            throw new InvalidOperationException($"{nameof(PortiaHttpOptions.MaxJsonBodyBytes)} must be positive.");

        var builder = endpoints.MapMcp(pattern).WithMetadata(new McpRequestSizeLimit(maximum))
            .RequireAuthorization();
        // The MCP endpoints share Portia's cross-origin rule, which refuses a request another browser origin
        // starts. That alone does not meet the Streamable HTTP rule against DNS rebinding: a page on a rebound
        // host name is same-origin with the host it reaches, so only ASP.NET Core host filtering (AllowedHosts),
        // which the application configures, refuses it.
        builder.Finally(endpoint =>
        {
            if (endpoint.RequestDelegate is not { } next)
                return;

            endpoint.RequestDelegate = context => PortiaHttpBinding.RejectCrossOrigin(context) is { } rejection
                ? rejection.ExecuteAsync(context)
                : PortiaMcpHttpMarker.InvokeAsync(() => next(context));
        });
        PortiaHttpBinding.ApplyStartupAdmission(builder);
        return builder;
    }

    sealed record McpRequestSizeLimit(long? MaxRequestBodySize) : IRequestSizeLimitMetadata;
}
