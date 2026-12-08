using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>Stores the source-generated roles of a request component.</summary>
/// <typeparam name="T">The declared component.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedRequestComponent<T> where T : class
{
    static Roles? RegisteredRoles;

    internal sealed record Roles(
        Action<IPortiaComponentRegistration>? Handler,
        Action<IPortiaComponentRegistration>? Authorizer,
        Action<IPortiaComponentRegistration>? Guard,
        Action<IPortiaComponentRegistration>? Behavior,
        Action<IPortiaComponentRegistration>? Events);

    internal static Roles? Load()
    {
        if (Volatile.Read(ref RegisteredRoles) is { } roles)
            return roles;

        // A host can refer to the type only as a generic argument, without calling into its module.
        RuntimeHelpers.RunModuleConstructor(typeof(T).Module.ModuleHandle);
        return Volatile.Read(ref RegisteredRoles);
    }

    /// <summary>Publishes metadata from the declaring assembly's module initializer.</summary>
    /// <param name="handler">Handler metadata, if implemented.</param>
    /// <param name="authorizer">Authorizer metadata, if implemented.</param>
    /// <param name="guard">Guard metadata, if implemented.</param>
    /// <param name="behavior">Behavior metadata, if implemented.</param>
    /// <param name="events">The assembly's shared event metadata, if present.</param>
    [SuppressMessage("Design", "CA1000", Justification = "Module initializers publish metadata to a slot specific to the component type.")]
    public static void Register(
        Action<IPortiaComponentRegistration>? handler,
        Action<IPortiaComponentRegistration>? authorizer,
        Action<IPortiaComponentRegistration>? guard,
        Action<IPortiaComponentRegistration>? behavior,
        Action<IPortiaComponentRegistration>? events
    )
    {
        var roles = new Roles(handler, authorizer, guard, behavior, events);

        if (Interlocked.CompareExchange(ref RegisteredRoles, roles, null) is not null)
            throw new InvalidOperationException($"Request component metadata is already registered for '{typeof(T)}'.");
    }
}
