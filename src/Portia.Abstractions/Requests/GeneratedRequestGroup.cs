using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>Receives the typed members of a generated request group.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IPortiaRequestGroupRegistration
{
    /// <summary>Contributes one selected request component role.</summary>
    void Add<TComponent>(RequestComponentRole role, AuthorizationStage stage, int order) where TComponent : class;
}

/// <summary>Stores request group metadata generated in the feature assembly.</summary>
/// <typeparam name="TGroup">The request group marker.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedRequestGroup<TGroup> where TGroup : class
{
    static Action<IPortiaRequestGroupRegistration>? Registration;

    internal static Action<IPortiaRequestGroupRegistration>? Load()
    {
        if (Volatile.Read(ref Registration) is { } registration)
            return registration;

        RuntimeHelpers.RunModuleConstructor(typeof(TGroup).Module.ModuleHandle);
        return Volatile.Read(ref Registration);
    }

    /// <summary>Publishes the group from its feature assembly's module initializer.</summary>
    [SuppressMessage("Design", "CA1000", Justification = "The module initializer publishes to the typed group slot.")]
    public static void Register(Action<IPortiaRequestGroupRegistration> register)
    {
        ArgumentNullException.ThrowIfNull(register);

        if (Interlocked.CompareExchange(ref Registration, register, null) is not null)
            throw new InvalidOperationException($"Request group metadata is already registered for '{typeof(TGroup)}'.");
    }
}
