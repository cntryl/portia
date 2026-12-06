using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

public sealed partial class PortiaBuilder
{
    /// <summary>Registers a named local read cache for use inside an application repository.</summary>
    /// <param name="name">The keyed service name and metrics label.</param>
    /// <param name="options">The cache and pending-load limits and absolute retention policy.</param>
    /// <param name="load">Loads an immutable value using the explicit key and a fresh application scope.</param>
    /// <typeparam name="TKey">An immutable key that includes every input to the load.</typeparam>
    /// <typeparam name="TValue">The immutable value to share. Use a nullable type when the value may be absent.</typeparam>
    /// <returns>The application builder.</returns>
    public PortiaBuilder AddLocalReadCache<TKey, TValue>(
        string name,
        LocalReadCacheOptions options,
        Func<IServiceProvider, TKey, CancellationToken, ValueTask<TValue?>> load
    ) where TKey : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(load);

        if (Services.Any(service => service.ServiceType == typeof(LocalReadCache<TKey, TValue>) && Equals(service.ServiceKey, name)))
            throw new InvalidOperationException($"A local read cache named '{name}' is already registered for these types.");

        _ = Services.AddKeyedSingleton(name, (provider, _) => new LocalReadCache<TKey, TValue>(name, options,
            provider.GetRequiredService<IServiceScopeFactory>(), load, provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None));
        return this;
    }
}
