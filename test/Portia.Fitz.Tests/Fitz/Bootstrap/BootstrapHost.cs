using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Builds hosts that run a bootstrap workload against a probe, for the Fitz fleet integration tests.</summary>
static class BootstrapHost
{
    internal static IHost Build(
        string name,
        StartupProbe probe,
        Action<PortiaBuilder> configure,
        bool activateWorkers = true,
        WorkloadScope scope = WorkloadScope.Global
    )
    {
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton(probe);
        var app = builder.Services.AddPortia().AddRequestHandler<StartupHandler>();
        configure(app);
        _ = app.AddBootstrap<StartupBootstrapHandler>(name, scope);

        if (activateWorkers)
            _ = app.AddWorkers();

        return builder.Build();
    }
}
