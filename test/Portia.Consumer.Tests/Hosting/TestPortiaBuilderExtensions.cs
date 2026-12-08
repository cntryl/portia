using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia.Consumer;

/// <summary>Registers typed consumer projectors over the account repository the test host composed.</summary>
static class TestPortiaBuilderExtensions
{
    public static PortiaBuilder AddTestProjector<TProjector>(
        this PortiaBuilder builder,
        string name,
        EventStreamPattern source,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : class, IProjector
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.AddProjector<TProjector>(name, source, configure);
        builder.Services.TryAddKeyedScoped<IProjectionStore>(name, static (services, _) =>
            services.GetRequiredService<IAccountRepository>());
        return builder;
    }
}
