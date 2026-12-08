using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia;

/// <summary>Registers typed test projectors over whichever test projection store the test composed.</summary>
public static class TestPortiaBuilderExtensions
{
    /// <summary>
    ///     Registers a typed projector and resolves its projection store from the test's own
    ///     <see cref="ITestProjectionRepository" /> or <see cref="IProjectionStore" /> registration.
    /// </summary>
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
            (IProjectionStore?)services.GetService<ITestProjectionRepository>()
            ?? services.GetRequiredService<IProjectionStore>());
        return builder;
    }

    /// <summary>Registers a typed projector over a store the test registered under its concrete type.</summary>
    public static PortiaBuilder AddTestProjector<TProjector, TStore>(
        this PortiaBuilder builder,
        string name,
        EventStreamPattern source,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : class, IProjector
        where TStore : class, IProjectionStore
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.AddProjector<TProjector>(name, source, configure);
        builder.Services.TryAddKeyedScoped<IProjectionStore>(name, static (services, _) =>
            services.GetRequiredService<TStore>());
        return builder;
    }

}
