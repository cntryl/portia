using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Composes the MCP host through the shared application root.</summary>
public static class McpComposition
{
    /// <summary>Registers the application's Core layers.</summary>
    public static PortiaBuilder Compose(IServiceCollection services) => services.AddShopApplication();
}
