using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Initializes the same Cassie schema plan used by hosted application startup.</summary>
public static class CassieSchemaInitialization
{
    /// <summary>Validates dependencies and initializes metadata and application schemas in order.</summary>
    /// <param name="services">The application's root service provider.</param>
    /// <param name="ct">Cancels schema initialization.</param>
    /// <returns>A task that completes when all registered schemas are ready.</returns>
    public static async ValueTask InitializeCassieSchemasAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        var plan = CassieSchemaPlan.Create(services.GetServices<CassieSchemaRegistration>(),
            services.GetServices<CassieSchemaRequirement>().Select(static requirement => requirement.Name));
        await services.GetRequiredService<CassieProjectionDatabase>().InitializeAsync(ct).ConfigureAwait(false);
        await using var scope = services.CreateAsyncScope();

        foreach (var schema in plan)
            await schema.Initialize(scope.ServiceProvider, ct).ConfigureAwait(false);
    }
}
