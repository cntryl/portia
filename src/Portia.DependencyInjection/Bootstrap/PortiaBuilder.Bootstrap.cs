using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia;

public sealed partial class PortiaBuilder
{
    /// <summary>Declares a bootstrap handler activated by <see cref="AddWorkers()"/> and assigned by the workload coordinator.</summary>
    /// <typeparam name="THandler">The application's startup handler.</typeparam>
    /// <param name="name">The stable workload name shared by the worker replicas.</param>
    /// <param name="scope">Runs one instance globally or one per active tenant.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <remarks>Attempts share the worker admission limit and use a fresh scope for each eligible retry.</remarks>
    public PortiaBuilder AddBootstrap<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        string name,
        WorkloadScope scope = WorkloadScope.Global
    ) where THandler : class, IBootstrapHandler
    {
        _ = IdentityText.Require(name, nameof(name));

        if (!Enum.IsDefined(scope))
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Choose a defined workload scope.");

        if (_catalog.Bootstraps.TryGetValue(name, out var existing))
        {
            return existing.HandlerType == typeof(THandler) && existing.Scope == scope
                ? this
                : throw new InvalidOperationException($"Conflicting workload registration '{name}'.");
        }

        if (_catalog.WorkloadNames.ContainsKey(name))
            throw new InvalidOperationException($"Conflicting workload registration '{name}'.");

        var registration = new BootstrapRegistration(name, scope, typeof(THandler),
            static provider => provider.GetRequiredService<THandler>());
        Services.TryAddScoped<THandler>();
        _ = Services.AddSingleton(registration);
        _catalog.Bootstraps.Add(name, registration);
        return this;
    }
}

sealed record BootstrapRegistration(
    string Name, WorkloadScope Scope, Type HandlerType, Func<IServiceProvider, IBootstrapHandler> Resolve);
