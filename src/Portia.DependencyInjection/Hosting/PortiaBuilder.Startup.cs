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
        Services.AddScoped<TCheck>();
        Services.AddSingleton(new StartupDependencyRegistration(name, Resolve<TCheck>, IsDefault: false));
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
        where TCheck : class, IStartupDependency
    {
        Services.AddScoped<TCheck>();
        Services.AddSingleton(new StartupDependencyRegistration(name, Resolve<TCheck>, IsDefault: true, setup));
    }

    static IStartupDependency Resolve<TCheck>(IServiceProvider services) where TCheck : class, IStartupDependency =>
        services.GetRequiredService<TCheck>();
}

sealed record StartupDependencyRegistration(
    string Name, Func<IServiceProvider, IStartupDependency>? Resolve, bool IsDefault,
    StartupDependencySetup? Setup = null);

sealed record StartupDependencySetup(
    Func<IServiceProvider, CancellationToken, ValueTask<StartupDependencyStatus>>? ConnectAsync = null,
    Func<IServiceProvider, CancellationToken, ValueTask<StartupDependencyStatus>>? PrepareAsync = null,
    Func<IServiceProvider, CancellationToken, ValueTask>? InitializeAsync = null);
