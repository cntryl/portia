using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cntryl.Portia;

/// <summary>Maps a host's Portia probes to HTTP endpoints.</summary>
public static class PortiaProbeEndpointExtensions
{
    /// <summary>Maps GET and HEAD on /startupz, /livez, and the selected readiness path under the supplied route builder.</summary>
    /// <param name="endpoints">The host or route group that exposes the probes.</param>
    /// <param name="readinessPath">The readiness route pattern.</param>
    /// <returns>A builder for applying conventions to all three endpoints.</returns>
    public static IEndpointConventionBuilder MapPortiaProbes(this IEndpointRouteBuilder endpoints, string readinessPath = "/readyz")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(readinessPath);
        var probes = endpoints.ServiceProvider.GetService<PortiaProbes>()
                     ?? throw new InvalidOperationException("MapPortiaProbes requires AddPortiaProbes().");
        var group = endpoints.MapGroup(string.Empty).ExcludeFromDescription();
        Map(group, "/startupz", probes, PortiaProbeKind.Startup);
        Map(group, "/livez", probes, PortiaProbeKind.Liveness);
        Map(group, readinessPath, probes, PortiaProbeKind.Readiness);
        return group;
    }

    static void Map(RouteGroupBuilder endpoints, string path, PortiaProbes probes, PortiaProbeKind kind)
    {
        _ = endpoints.MapMethods(path, [HttpMethods.Get, HttpMethods.Head], async context =>
        {
            var report = await probes.CheckAsync(kind, context.RequestAborted).ConfigureAwait(false);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = report.Status == HealthStatus.Healthy
                ? StatusCodes.Status200OK
                : StatusCodes.Status503ServiceUnavailable;
        });
    }
}
