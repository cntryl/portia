using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia;

public sealed partial class PortiaBuilder
{
    /// <summary>Declares a bootstrap handler activated by <see cref="AddWorkers()"/> and assigned by the workload coordinator.</summary>
    /// <typeparam name="THandler">The application's startup handler.</typeparam>
    /// <param name="name">The stable workload name shared by the worker replicas.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <remarks>Attempts share the worker admission limit and use a fresh scope for each eligible retry.</remarks>
    public PortiaBuilder AddBootstrap<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        string name
    ) where THandler : class, IBootstrapHandler =>
        AddBootstrap<THandler>(name, WorkloadScope.Global, new BootstrapOptions());

    /// <summary>Declares a bootstrap handler for one workload scope.</summary>
    /// <typeparam name="THandler">The application's startup handler.</typeparam>
    /// <param name="name">The stable workload name shared by the worker replicas.</param>
    /// <param name="scope">Runs one instance globally or one per active tenant.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddBootstrap<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        string name,
        WorkloadScope scope
    ) where THandler : class, IBootstrapHandler =>
        AddBootstrap<THandler>(name, scope, new BootstrapOptions());

    /// <summary>Declares a bootstrap with scoped prerequisite checks.</summary>
    /// <typeparam name="THandler">The application's startup handler.</typeparam>
    /// <param name="name">The stable workload name shared by the worker replicas.</param>
    /// <param name="configure">Declares prerequisites checked in each bootstrap attempt scope.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddBootstrap<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        string name,
        Action<BootstrapOptions> configure
    ) where THandler : class, IBootstrapHandler
        => AddBootstrap<THandler>(name, WorkloadScope.Global, configure);

    /// <summary>Declares a scoped bootstrap with prerequisite checks.</summary>
    /// <typeparam name="THandler">The application's startup handler.</typeparam>
    /// <param name="name">The stable workload name shared by the worker replicas.</param>
    /// <param name="scope">Runs one instance globally or one per active tenant.</param>
    /// <param name="configure">Declares prerequisites checked in each bootstrap attempt scope.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddBootstrap<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        string name,
        WorkloadScope scope,
        Action<BootstrapOptions> configure
    ) where THandler : class, IBootstrapHandler
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new BootstrapOptions();
        configure(options);
        return AddBootstrap<THandler>(name, scope, options);
    }

    PortiaBuilder AddBootstrap<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        string name,
        WorkloadScope scope,
        BootstrapOptions options
    ) where THandler : class, IBootstrapHandler
    {
        _ = IdentityText.Require(name, nameof(name));

        if (!Enum.IsDefined(scope))
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Choose a defined workload scope.");

        if (_catalog.Bootstraps.TryGetValue(name, out var existing))
        {
            return existing.Scope == scope && existing.HandlerType == typeof(THandler) &&
                   existing.Prerequisites.SequenceEqual(options.Prerequisites)
                ? this
                : throw new InvalidOperationException($"Conflicting workload registration '{name}'.");
        }

        if (_catalog.WorkloadNames.ContainsKey(name))
            throw new InvalidOperationException($"Conflicting workload registration '{name}'.");

        _ = AddProcessorStatus();
        var registration = new BootstrapRegistration(name, scope, typeof(THandler), options.Prerequisites,
            static provider => provider.GetRequiredService<THandler>());
        Services.TryAddScoped<THandler>();

        foreach (var register in options.Registrations)
            register(Services);

        _ = Services.AddSingleton(registration);
        _catalog.Bootstraps.Add(name, registration);
        return this;
    }
}

/// <summary>Configures scoped checks that must be ready before a bootstrap command runs.</summary>
public sealed class BootstrapOptions
{
    readonly List<Type> _prerequisites = [];
    readonly List<Action<IServiceCollection>> _registrations = [];

    /// <summary>Registers a scoped prerequisite for this bootstrap.</summary>
    /// <typeparam name="TPrerequisite">The prerequisite check type.</typeparam>
    public void AddPrerequisite<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPrerequisite>()
        where TPrerequisite : class, IBootstrapPrerequisite
    {
        var type = typeof(TPrerequisite);

        if (!_prerequisites.Contains(type))
        {
            _prerequisites.Add(type);
            _registrations.Add(static services => services.TryAddScoped<TPrerequisite>());
        }
    }

    internal Type[] Prerequisites => [.. _prerequisites];
    internal Action<IServiceCollection>[] Registrations => [.. _registrations];
}

sealed record BootstrapRegistration(
    string Name, WorkloadScope Scope, Type HandlerType, Type[] Prerequisites,
    Func<IServiceProvider, IBootstrapHandler> Resolve);
