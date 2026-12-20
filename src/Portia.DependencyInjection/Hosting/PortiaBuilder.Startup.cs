using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

public sealed partial class PortiaBuilder
{
    /// <summary>Requires a scoped dependency check. An explicit registration replaces a provider default with the same name.</summary>
    /// <typeparam name="TCheck">The scoped check resolved for each attempt.</typeparam>
    /// <param name="name">The dependency name, using ordinal comparison.</param>
    /// <returns>The same builder for further composition.</returns>
    public PortiaBuilder RequireDependency<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCheck>(string name)
        where TCheck : class, IStartupDependency
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        RegisterDependency<TCheck>(name, setup: null, isDefault: false);
        return this;
    }

    /// <summary>Requires a dependency and initializes its application schema before admitting work.</summary>
    /// <typeparam name="TCheck">The scoped dependency check.</typeparam>
    /// <param name="name">The dependency name, using ordinal comparison.</param>
    /// <param name="initialize">Runs once after startup checks and preparation succeed, within the startup budget.</param>
    /// <returns>The same builder for further composition.</returns>
    public PortiaBuilder RequireDependency<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCheck>(
        string name,
        Func<IServiceProvider, CancellationToken, ValueTask> initialize
    ) where TCheck : class, IStartupDependency
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(initialize);
        RegisterDependency<TCheck>(name, new StartupDependencySetup(InitializeAsync: initialize), isDefault: false);
        return this;
    }

    /// <summary>Removes a requirement and its automatic provider setup. The application then owns provider startup.</summary>
    /// <param name="name">The dependency to remove.</param>
    /// <returns>The same builder for further composition.</returns>
    public PortiaBuilder RemoveRequiredDependency(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Services.AddSingleton(new StartupDependencyRegistration(name, null, IsDefault: false));
        return this;
    }

    internal void RequireProviderDependency<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCheck>(
            string name,
            StartupDependencySetup setup
        )
        where TCheck : class, IStartupDependency => RegisterDependency<TCheck>(name, setup, isDefault: true);

    void RegisterDependency<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCheck>(
            string name,
            StartupDependencySetup? setup,
            bool isDefault
        )
        where TCheck : class, IStartupDependency
    {
        // Resolve only the selected registration. ValidateOnBuild must not activate checks that an application removed.
        var key = new object();
        Services.AddKeyedScoped<TCheck>(key, static (provider, _) => ActivatorUtilities.CreateInstance<TCheck>(provider));
        Services.AddSingleton(new StartupDependencyRegistration(name,
            provider => provider.GetRequiredKeyedService<TCheck>(key), isDefault, setup));
    }
}

sealed record StartupDependencyRegistration(
    string Name, Func<IServiceProvider, IStartupDependency>? Resolve, bool IsDefault,
    StartupDependencySetup? Setup = null);

sealed record StartupDependencySetup(
    Func<IServiceProvider, CancellationToken, ValueTask<StartupDependencyStatus>>? ConnectAsync = null,
    Func<IServiceProvider, CancellationToken, ValueTask<StartupDependencyStatus>>? PrepareAsync = null,
    Func<IServiceProvider, CancellationToken, ValueTask>? InitializeAsync = null);
