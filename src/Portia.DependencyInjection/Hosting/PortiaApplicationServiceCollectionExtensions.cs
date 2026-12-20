using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Registers shared Portia application setup in the standard DI container.</summary>
public static class PortiaApplicationServiceCollectionExtensions
{
    static readonly ConditionalWeakTable<IServiceCollection, PortiaBuilder> Builders = [];

    // A private gate, not the caller's IServiceCollection: locking a public object another
    // library may also lock is how unrelated registration code ends up contending.
    static readonly Lock Gate = new();

    /// <summary>Creates or resumes the application's fluent Portia composition root.</summary>
    /// <param name="services">The application's service collection.</param>
    /// <returns>
    ///     The builder for this service collection — the same instance on every call, so shared
    ///     setup can be composed from more than one place.
    /// </returns>
    public static PortiaBuilder AddPortia(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        PortiaBuilder builder;
        lock (Gate)
        {
            if (Builders.TryGetValue(services, out var existing))
            {
                builder = existing;
            }
            else
            {
                builder = new PortiaBuilder(services);
                Builders.Add(services, builder);
                _ = services.AddSingleton(builder);
            }
        }

        services.TryAddScoped(provider => new AggregateRepository(provider.GetRequiredService<IEventStore>()));
        // Scoped, never singleton: both capabilities are the one repository instance for this scope.
        services.TryAddScoped<IAggregateReader>(static provider => provider.GetRequiredService<AggregateRepository>());
        services.TryAddScoped<IAggregateWriter>(static provider => provider.GetRequiredService<AggregateRepository>());
        services.TryAddScoped<IAggregateExecutor>(static provider => new AggregateExecutor(
            provider.GetRequiredService<IAggregateReader>(), provider.GetRequiredService<IAggregateWriter>(),
            provider.GetService<TimeProvider>()));
        services.TryAddScoped<ProjectionFreshnessObserver>();
        services.TryAddScoped<WorkloadContext>();
        services.TryAddScoped<IRequestBus, RequestBus>();
        services.TryAddSingleton(static provider => provider.GetRequiredService<PortiaBuilder>().Contracts);
        services.TryAddSingleton(static provider => new RequestRegistry(
            provider.GetServices<RequestHandlerRegistration>(), provider.GetServices<RequestAuthorizerRegistration>(),
            provider.GetServices<RequestPipelineBehaviorRegistration>(),
            provider.GetServices<RequestGuardRegistration>(),
            provider.GetServices<RequestTransportRegistration>(),
            provider.GetRequiredService<PortiaBuilder>().AuthorizationRequirement(),
            provider.GetRequiredService<PortiaBuilder>().RequestActorAuthorizationRequired,
            provider.GetRequiredService<PortiaBuilder>().ActorPolicies));
        services.TryAddSingleton<PortiaStartupValidationRegistry>();
        services.AddOptions<PortiaStartupOptions>();
        services.TryAddSingleton<PortiaDependencyStartup>();
        // Keyed, so an application's own JsonSerializerOptions never becomes Portia's wire format.
        services.TryAddKeyedSingleton(PortiaServiceKeys.Json,
            static (provider, _) => provider.GetRequiredService<PortiaBuilder>().BuildJsonOptions());
        services.TryAddSingleton(PortiaEventServiceCollectionExtensions.BuildCatalog);
        services.TryAddSingleton<IDomainEventSerializer>(provider => new JsonDomainEventSerializer(
            provider.GetRequiredService<DomainEventTypeCatalog>(), provider.GetServices<IJsonDomainEventUpcaster>(),
            provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json)));
        services.TryAddSingleton<IReactorPrincipalProvider, SystemReactorPrincipalProvider>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PortiaStartupValidator>());
        return builder;
    }
}
