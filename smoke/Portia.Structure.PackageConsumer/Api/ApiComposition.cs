using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Composes the API host through the shared application root.</summary>
public static class ApiComposition
{
    /// <summary>Registers the application's Core layers.</summary>
    public static PortiaBuilder Compose(IServiceCollection services) =>
#if OMIT_SHARED_LAYER
        services.AddPortia();
#else
        services.AddShopApplication();
#endif
}
