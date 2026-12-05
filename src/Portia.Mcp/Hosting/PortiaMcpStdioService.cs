using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Server;

namespace Cntryl.Portia;

sealed class PortiaMcpStdioService(
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    PortiaDependencyStartup startup) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await startup.WaitForAdmissionAsync(stoppingToken).ConfigureAwait(false))
            return;

        try
        {
            var session = services.GetRequiredService<McpServer>();
            await session.RunAsync(stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            lifetime.StopApplication();
        }
    }
}
