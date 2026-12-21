using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia;

public sealed partial class PortiaBuilder
{
    /// <summary>Registers a projection store and its unkeyed ports against one scoped instance.</summary>
    /// <param name="factory">Creates the store for one scope.</param>
    /// <param name="ports">Closed interface types implemented by the store.</param>
    /// <returns>The same builder for further composition.</returns>
    /// <remarks>A disposable store should tolerate repeated disposal through its DI aliases.</remarks>
    public PortiaBuilder AddProjectionStore<TStore>(
        Func<IServiceProvider, TStore> factory,
        params Type[] ports
    ) where TStore : class, IProjectionStore
    {
        ArgumentNullException.ThrowIfNull(factory);

        if (HasPort<TStore>())
            throw new InvalidOperationException($"Projection store '{typeof(TStore)}' already has an unkeyed registration.");

        ValidateProjectionPorts<TStore>(ports, preserveExisting: false);
        Services.AddScoped(factory);
        AddProjectionPorts<TStore>(ports);
        return this;
    }

    /// <summary>Fills unregistered ports from an existing scoped projection store.</summary>
    /// <param name="ports">Closed interface types implemented by the store.</param>
    /// <returns>The same builder for further composition.</returns>
    /// <remarks>A disposable store should tolerate repeated disposal through its DI aliases.</remarks>
    public PortiaBuilder ExposeProjectionStore<TStore>(params Type[] ports) where TStore : class, IProjectionStore
    {
        var store = typeof(TStore);
        var existing = Services.Where(service => service.ServiceType == store && !service.IsKeyedService).ToArray();

        if (existing is not [{ Lifetime: ServiceLifetime.Scoped }])
            throw new InvalidOperationException($"Projection store '{store}' must have one unkeyed scoped registration.");

        ValidateProjectionPorts<TStore>(ports, preserveExisting: true);
        AddProjectionPorts<TStore>(ports);
        return this;
    }

    void ValidateProjectionPorts<TStore>(Type[] ports, bool preserveExisting)
    {
        ArgumentNullException.ThrowIfNull(ports);
        var store = typeof(TStore);
        var names = new HashSet<Type>();

        foreach (var port in ports)
        {
            if (port is null || port == store || !port.IsInterface || port.ContainsGenericParameters || !port.IsAssignableFrom(store))
                throw new ArgumentException($"'{port}' is not a closed port implemented by '{store}'.", nameof(ports));

            if (!names.Add(port))
                throw new InvalidOperationException($"Projection port '{port}' is listed more than once.");

            if (!preserveExisting && HasPort(port))
                throw new InvalidOperationException($"Projection port '{port}' already has an unkeyed registration.");
        }
    }

    void AddProjectionPorts<TStore>(Type[] ports) where TStore : class, IProjectionStore
    {
        foreach (var port in ports)
            Services.TryAddScoped(port, static scope => scope.GetRequiredService<TStore>());
    }

    /// <summary>Reports whether the composition contains an unkeyed registration for a port.</summary>
    public bool HasPort<TPort>() => HasPort(typeof(TPort));

    bool HasPort(Type port) => Services.Any(service => service.ServiceType == port && !service.IsKeyedService);
}
