using Cntryl.Portia.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Registers the Core layers once for API, MCP, and worker hosts.</summary>
public static class ApplicationComposition
{
    /// <summary>Composes the shared application.</summary>
    public static PortiaBuilder AddShopApplication(this IServiceCollection services) =>
        services.AddPortia().AddOrdersLayer();
}
