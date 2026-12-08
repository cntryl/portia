using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

static class ProjectorConstructor<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProjector>
{
    static readonly Type[] Ports = FindConstructorPorts();

    internal static bool AcceptsPort(Type port) => Array.IndexOf(Ports, port) >= 0;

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
