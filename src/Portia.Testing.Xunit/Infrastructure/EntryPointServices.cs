using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Testing;

// Observe the hosted services the runtime actually starts. Resolving the collection again
// would miss the running instances when an application registers transient hosted services.
sealed class EntryPointServices : IServiceProviderFactory<IServiceCollection>, IHostedLifecycleService
{
    readonly Lock _gate = new();
    readonly HashSet<BackgroundService> _backgroundServices = [with(ReferenceEqualityComparer.Instance)];
    Task _scopeDisposal = Task.CompletedTask;
    Task? _backgroundDrain;
    volatile bool _abandoned;
    bool _hostedStartupAllowed;

    internal Exception? StartupCleanupFailure { get; private set; }

    public IServiceCollection CreateBuilder(IServiceCollection services) => services;

    public IServiceProvider CreateServiceProvider(IServiceCollection services)
    {
        // The fixture bounds the caller's wait while the hosted services continue draining.
        services.PostConfigure<HostOptions>(options => options.ShutdownTimeout = Timeout.InfiniteTimeSpan);

        return new ObservedProvider(services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        }), this);
    }

    internal void HoldRootUntilScopeDisposes(Task scopeDisposal) => Volatile.Write(ref _scopeDisposal, scopeDisposal);

    internal void AbandonStartup() => _abandoned = true;

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (_abandoned)
            return Task.FromException(new OperationCanceledException("The test abandoned this application before it started."));

        _hostedStartupAllowed = true;
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // Preserve the task handles before application cleanup can clear them. The host owns
    // reporting task faults, while the fixture needs proof that execution has ended.
    Task CaptureBackgroundDrain()
    {
        lock (_gate)
            return _backgroundDrain ??= Task.WhenAll(_backgroundServices.Select(static service => service.ExecuteTask).OfType<Task>());
    }

    internal async Task WaitForBackgroundServicesAsync() =>
        await CaptureBackgroundDrain().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    sealed class ObservedProvider(ServiceProvider provider, EntryPointServices owner)
        : IKeyedServiceProvider, IDisposable, IAsyncDisposable
    {
        IHost? _host;

        public object? GetService(Type serviceType)
        {
            var service = provider.GetService(serviceType);

            if (serviceType == typeof(IHost) && service is IHost host)
                return LazyInitializer.EnsureInitialized(ref _host, () => new ObservedHost(host, owner));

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
            _ = owner.CaptureBackgroundDrain();
            provider.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            await Volatile.Read(ref owner._scopeDisposal).ConfigureAwait(false);
            _ = owner.CaptureBackgroundDrain();
            await provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    sealed class ObservedHost(IHost host, EntryPointServices owner) : IHost, IAsyncDisposable
    {
        public IServiceProvider Services => host.Services;

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                await host.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (owner._hostedStartupAllowed)
            {
                // RunAsync goes straight to Dispose after a start failure. Stop through
                // the real host first so hosted services get their usual shutdown hooks.
                try
                {
                    await StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanup)
                {
                    owner.StartupCleanupFailure = cleanup;
                }

                throw;
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            var drain = owner.CaptureBackgroundDrain();

            try
            {
                await host.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // A hosted service's stop hook can return while its background task is still running.
                await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        public void Dispose() => host.Dispose();

        public async ValueTask DisposeAsync()
        {
            if (host is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else
                host.Dispose();
        }
    }
}
