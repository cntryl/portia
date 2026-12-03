using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Testing;

// Observe the hosted services the runtime actually starts. Resolving the collection again
// would miss the running instances when an application registers transient hosted services.
sealed class EntryPointServices : IServiceProviderFactory<IServiceCollection>
{
    readonly Lock _gate = new();
    readonly HashSet<BackgroundService> _backgroundServices = [with(ReferenceEqualityComparer.Instance)];
    Task _scopeDisposal = Task.CompletedTask;

    public IServiceCollection CreateBuilder(IServiceCollection services) => services;

    public IServiceProvider CreateServiceProvider(IServiceCollection services) =>
        new ObservedProvider(services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        }), this);

    internal void HoldRootUntilScopeDisposes(Task scopeDisposal) => Volatile.Write(ref _scopeDisposal, scopeDisposal);

    internal async Task WaitForBackgroundServicesAsync()
    {
        BackgroundService[] services;
        lock (_gate)
            services = [.. _backgroundServices];

        var executions = services.Select(static service => service.ExecuteTask).OfType<Task>();
        // The host owns background fault reporting. Here we wait for execution to end before
        // releasing providers, even when RunAsync skipped StopAsync after a startup failure.
        await Task.WhenAll(executions).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    sealed class ObservedProvider(ServiceProvider provider, EntryPointServices owner)
        : IKeyedServiceProvider, IDisposable, IAsyncDisposable
    {
        public object? GetService(Type serviceType)
        {
            var service = provider.GetService(serviceType);

            if (serviceType == typeof(IEnumerable<IHostedService>) && service is IEnumerable<IHostedService> hosted)
            {
                lock (owner._gate)
                    owner._backgroundServices.UnionWith(hosted.OfType<BackgroundService>());
            }

            return service;
        }

        public object? GetKeyedService(Type serviceType, object? serviceKey) =>
            provider.GetKeyedService(serviceType, serviceKey);

        public object GetRequiredKeyedService(Type serviceType, object? serviceKey) =>
            provider.GetRequiredKeyedService(serviceType, serviceKey);

        public void Dispose()
        {
            Volatile.Read(ref owner._scopeDisposal).GetAwaiter().GetResult();
            provider.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            await Volatile.Read(ref owner._scopeDisposal).ConfigureAwait(false);
            await provider.DisposeAsync().ConfigureAwait(false);
        }
    }
}
