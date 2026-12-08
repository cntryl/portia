using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

static class ProjectorConstructor<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProjector>
{
    static readonly Type[] Ports = FindConstructorPorts();

    internal static bool AcceptsPort(Type port) => Array.IndexOf(Ports, port) >= 0;

    // A directly keyed store has no declared port. Infer it only when the choice is unambiguous.
    internal static Type? InferPort(Type store)
    {
        Type? match = null;

        foreach (var port in Ports)
        {
            if (port == typeof(object) || !port.IsAssignableFrom(store))
                continue;

            if (match is not null)
                return null;

            match = port;
        }

        return match;
    }

    static Type[] FindConstructorPorts()
    {
        var constructors = typeof(TProjector).GetConstructors();
        var preferred = Array.FindAll(constructors,
            static constructor => constructor.IsDefined(typeof(ActivatorUtilitiesConstructorAttribute), false));

        var candidates = preferred.Length == 0 ? constructors : preferred;

        if (candidates.Length == 0)
            return [];

        var ports = GetPorts(candidates[0]).ToHashSet();

        foreach (var constructor in candidates.AsSpan(1))
            ports.IntersectWith(GetPorts(constructor));

        return [.. ports];

        static IEnumerable<Type> GetPorts(System.Reflection.ConstructorInfo constructor) =>
            constructor.GetParameters()
                .Where(static parameter => !parameter.IsDefined(typeof(FromKeyedServicesAttribute), false)
                                           && !parameter.IsDefined(typeof(ServiceKeyAttribute), false))
                .Select(static parameter => parameter.ParameterType);
    }
}

// Constructor activation resolves the exact port to the store already selected for the checkpoint.
// Other services, including keyed dependencies, still come from the original scope.
sealed class ProjectorServices(IServiceProvider services, Type port, IProjectionStore store)
    : IKeyedServiceProvider, IServiceProviderIsKeyedService
{
    readonly IServiceProviderIsService? _available = services.GetService<IServiceProviderIsService>();

    public object? GetService(Type serviceType) => serviceType == port ? store
        : serviceType == typeof(IServiceProviderIsService) && _available is not null ? this : services.GetService(serviceType);

    public object? GetKeyedService(Type serviceType, object? serviceKey) =>
        (services as IKeyedServiceProvider)?.GetKeyedService(serviceType, serviceKey);

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey) =>
        services.GetRequiredKeyedService(serviceType, serviceKey);

    public bool IsService(Type serviceType) => serviceType == port || _available?.IsService(serviceType) == true;

    public bool IsKeyedService(Type serviceType, object? serviceKey) =>
        _available is IServiceProviderIsKeyedService keyed && keyed.IsKeyedService(serviceType, serviceKey);
}
