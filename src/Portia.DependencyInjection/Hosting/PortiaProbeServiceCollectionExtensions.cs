using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Registers lifecycle probes and required readiness checks for any Portia host.</summary>
public static class PortiaProbeServiceCollectionExtensions
{
    /// <summary>Registers the probe service and returns the standard health-check builder.</summary>
    /// <param name="services">The host's service registrations.</param>
    /// <returns>The builder used to register required readiness checks.</returns>
    public static IHealthChecksBuilder AddPortiaProbes(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static provider => new PortiaProbes(
            provider.GetRequiredService<IHostApplicationLifetime>(), provider.GetRequiredService<HealthCheckService>(),
            provider.GetService<PortiaDependencyStartup>()));
        return services.AddHealthChecks().AddCheck<WorkerRuntimeReadinessCheck>("portia_worker_runtime",
            failureStatus: HealthStatus.Unhealthy, tags: [PortiaProbes.ReadinessTag]);
    }

    /// <summary>Registers a health check whose healthy result is required for host readiness.</summary>
    /// <typeparam name="TCheck">The application or provider health check.</typeparam>
    /// <param name="builder">The host's health-check builder.</param>
    /// <param name="name">The unique name used in readiness diagnostics.</param>
    /// <param name="timeout">The timeout for this check. The default is five seconds.</param>
    /// <returns>The health-check builder, for chaining.</returns>
    public static IHealthChecksBuilder AddReadinessCheck<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCheck>(
        this IHealthChecksBuilder builder,
        string name,
        TimeSpan? timeout = null
    ) where TCheck : class, IHealthCheck
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddCheck<TCheck>(name, failureStatus: HealthStatus.Unhealthy, tags: [PortiaProbes.ReadinessTag],
            timeout: timeout ?? TimeSpan.FromSeconds(5));
    }
}
