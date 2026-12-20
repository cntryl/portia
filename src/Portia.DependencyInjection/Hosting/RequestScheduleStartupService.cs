using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

sealed class RequestScheduleStartupService(
    IEnumerable<IRequestScheduleDeclaration> declarations,
    IServiceProvider services,
    PortiaDependencyStartup startup,
    ScheduleRuntimeStatusRegistry? schedules = null) : IHostedLifecycleService
{
    IRequestScheduler? _scheduler;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var catalog = services.GetService<RequestTransportCatalog>()
            ?? new RequestTransportCatalog(services.GetServices<RequestTransportRegistration>());

        foreach (var declaration in declarations)
            declaration.Validate(catalog);

        _scheduler = services.GetService(typeof(IRequestScheduler)) as IRequestScheduler
                     ?? throw new InvalidOperationException(
                         "Portia startup schedules require an IRequestScheduler. Configure a scheduling provider, such as AddFitz(), before starting workers.");

        return Task.CompletedTask;
    }

    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        await startup.RunOrJoinAsync(cancellationToken).ConfigureAwait(false);

        if (startup.IsAcceptingWork)
            await EnsureAsync(_scheduler!, cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    async Task EnsureAsync(IRequestScheduler scheduler, CancellationToken cancellationToken)
    {
        var ordinal = 0;

        foreach (var declaration in declarations)
        {
            var route = await declaration.EnsureAsync(scheduler, cancellationToken).ConfigureAwait(false);
            schedules?.Register(route, ++ordinal);
        }
    }
}
