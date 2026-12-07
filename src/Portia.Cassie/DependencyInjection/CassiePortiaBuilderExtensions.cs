using System.Diagnostics.CodeAnalysis;
using Cntryl.Cassie.Connection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia;

/// <summary>Connects native Cassie repositories to Portia's existing projector lifecycle.</summary>
public static class CassiePortiaBuilderExtensions
{
    /// <summary>Registers a shared Cassie data source and checkpoint metadata that a hosted application verifies at startup.</summary>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="connectionString">The native Cassie connection string.</param>
    /// <param name="checkpointTable">The unqualified metadata table in the application's Cassie database.</param>
    /// <param name="writePolicy">The transaction durability declaration for projection writes.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassie(
        this PortiaBuilder builder,
        string connectionString,
        string checkpointTable = CassiePasswordProviderOptions.DefaultCheckpointTable,
        CassieProjectionWritePolicy writePolicy = CassieProjectionWritePolicy.CassieDefault
    ) => RegisterCassie(builder, connectionString, checkpointTable, writePolicy, null);

    /// <summary>Registers Cassie projections with a password supplied on each new physical connection.</summary>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="options">The passwordless connection settings and host callback.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassie(this PortiaBuilder builder, CassiePasswordProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.PasswordProvider);
        return RegisterCassie(builder, options.ConnectionString, options.CheckpointTable, options.WritePolicy, options.PasswordProvider);
    }

    static PortiaBuilder RegisterCassie(
        PortiaBuilder builder,
        string connectionString,
        string checkpointTable,
        CassieProjectionWritePolicy writePolicy,
        Func<IServiceProvider, CancellationToken, ValueTask<string>>? passwordProvider
    )
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        if (!Enum.IsDefined(writePolicy))
            throw new ArgumentOutOfRangeException(nameof(writePolicy));

        if (passwordProvider is not null)
        {
            CassieConnectionStringBuilder settings = [with(connectionString)];

            if (settings.ContainsKey("Password"))
            {
                throw new ArgumentException(
                    "A password provider cannot be combined with a Password connection string entry.",
                    nameof(connectionString));
            }
        }

        if (builder.Services.Any(static service => service.ServiceType == typeof(CassieProjectionDatabase)
                                                   || service.ServiceType == typeof(CassieDataSource)))
        {
            throw new InvalidOperationException("Cassie projection services are already configured.");
        }

        builder.Services.AddSingleton(provider =>
        {
            var clock = provider.GetService<TimeProvider>() ?? TimeProvider.System;
            return passwordProvider is null
                ? new CassieDataSource(connectionString, clock)
                : new CassieDataSource(connectionString, clock, token => passwordProvider(provider, token));
        });
        builder.Services.AddSingleton(sp =>
            new CassieProjectionDatabase(sp.GetRequiredService<CassieDataSource>(), checkpointTable, writePolicy));
        builder.Services.TryAddSingleton<CassieSchemaInitializationCoordinator>();
        builder.RequireProviderDependency<CassieStartupDependency>("cassie", new StartupDependencySetup(
            PrepareAsync: CassieStartupDependency.PrepareAsync,
            InitializeAsync: CassieSchemaInitialization.InitializeCassieSchemasAsync));
        return builder;
    }

    /// <summary>Registers application-owned schema initialization and its dependencies.</summary>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="name">The stable schema registration name.</param>
    /// <param name="initialize">Initializes application objects using services from the host scope.</param>
    /// <param name="dependencies">Schema registrations that must initialize first.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassieSchema(
        this PortiaBuilder builder,
        string name,
        Func<IServiceProvider, CancellationToken, ValueTask> initialize,
        params string[] dependencies
    )
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(initialize);
        ArgumentNullException.ThrowIfNull(dependencies);

        foreach (var dependency in dependencies)
            ArgumentException.ThrowIfNullOrWhiteSpace(dependency);

        builder.Services.AddSingleton(new CassieSchemaRegistration(name, initialize, [.. dependencies]));
        return builder;
    }

    /// <summary>Registers a scoped application repository and a projector through Portia's standard runner.</summary>
    /// <typeparam name="TProjector">The application's typed projector.</typeparam>
    /// <typeparam name="TRepository">Its Cassie repository, also injectable by query handlers.</typeparam>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="name">The stable projector name also supplied to the repository's base constructor.</param>
    /// <param name="scope">Whether this projector runs globally or once per tenant.</param>
    /// <param name="schemaName">The registered application schema used by this projector.</param>
    /// <param name="configure">Optional processing, polling, and retry settings.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassieProjection<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TProjector,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TRepository>(
        this PortiaBuilder builder,
        string name,
        WorkloadScope scope,
        string schemaName,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : Projector
        where TRepository : CassieProjectionRepository
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);
        builder.Services.AddSingleton(new CassieSchemaRequirement(schemaName));
        builder.Services.TryAddScoped<TRepository>();
        return builder.AddProjector<TProjector>(name, scope, configure);
    }

    /// <summary>Registers a versioned projector that creates its owned tables during rebuild.</summary>
    /// <typeparam name="TProjector">The application's projector.</typeparam>
    /// <typeparam name="TRepository">The repository that declares the projection version.</typeparam>
    /// <param name="builder">The host composition.</param>
    /// <param name="scope">Whether to run globally or per tenant.</param>
    /// <param name="configure">Optional batching, polling, and retry settings.</param>
    /// <returns>The same builder for further composition.</returns>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "The overloads have different required arguments.")]
    public static PortiaBuilder AddCassieProjection<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProjector,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRepository>(
        this PortiaBuilder builder,
        WorkloadScope scope,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : Projector
        where TRepository : CassieProjectionRepository, ICassieVersionedProjectionRepository
    {
        ArgumentNullException.ThrowIfNull(builder);
        var declared = TRepository.ProjectionVersion;
        ArgumentNullException.ThrowIfNull(declared);
        _ = builder.AddProjector<TProjector>(declared.ComponentName, scope, ConfigureVersion(declared, configure));
        builder.Services.TryAddScoped<TRepository>();
        return builder;
    }

    /// <summary>Registers typed handlers over an explicit source using the Cassie repository's declared version.</summary>
    /// <typeparam name="TProjector">The application's typed projector.</typeparam>
    /// <typeparam name="TRepository">The scoped Cassie repository for reads, writes, and checkpointing.</typeparam>
    /// <param name="builder">The host composition.</param>
    /// <param name="source">The event source to replay and follow.</param>
    /// <param name="create">Optional factory for custom activation. The default injects the selected repository into the constructor.</param>
    /// <param name="configure">Optional batching, polling, and retry settings.</param>
    /// <returns>The same builder for further composition.</returns>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "The event source and factory distinguish typed registrations.")]
    public static PortiaBuilder AddCassieProjection<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProjector,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRepository>(
        this PortiaBuilder builder,
        EventStreamPattern source,
        Func<TRepository, IServiceProvider, TProjector>? create = null,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : class, IProjector
        where TRepository : CassieProjectionRepository, ICassieVersionedProjectionRepository
    {
        ArgumentNullException.ThrowIfNull(builder);
        var declared = TRepository.ProjectionVersion;
        ArgumentNullException.ThrowIfNull(declared);
        _ = builder.AddProjector<TProjector, TRepository>(declared.ComponentName, source, create, ConfigureVersion(declared, configure));
        builder.Services.TryAddScoped<TRepository>();
        return builder;
    }

    static Action<WorkloadOptions> ConfigureVersion(CassieProjectionVersion declared, Action<WorkloadOptions>? configure) =>
        options =>
        {
            configure?.Invoke(options);

            if (options.Processing.Version is { } version && version != declared.Version)
            {
                throw new InvalidOperationException(
                    $"Projector '{declared.ComponentName}' uses version {declared.Version} from its repository, not {version}.");
            }

            options.Processing = options.Processing with { Version = declared.Version };
        };

    /// <summary>Registers a scoped typed projector and its application-owned Cassie schema.</summary>
    /// <typeparam name="TProjector">The application's typed projector.</typeparam>
    /// <typeparam name="TStore">The scoped projection store owned by the projector.</typeparam>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="name">The stable projector and checkpoint name.</param>
    /// <param name="source">The event streams consumed by the projector.</param>
    /// <param name="schemaName">The registered application-owned Cassie schema required by this projector.</param>
    /// <param name="create">Optional factory for custom activation. The default injects the selected repository into the constructor.</param>
    /// <param name="configure">Optional processing, polling, and retry settings.</param>
    /// <param name="resolveStore">Optional resolver for an application-registered store. Without it, the repository is registered as scoped.</param>
    /// <returns>The same builder for further composition.</returns>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "The explicit source and schema name distinguish this registration.")]
    public static PortiaBuilder AddCassieProjection<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProjector,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>(
        this PortiaBuilder builder,
        string name,
        EventStreamPattern source,
        string schemaName,
        Func<TStore, IServiceProvider, TProjector>? create = null,
        Action<WorkloadOptions>? configure = null,
        Func<IServiceProvider, TStore>? resolveStore = null
    )
        where TProjector : class, IProjector
        where TStore : CassieProjectionRepository
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);
        _ = builder.AddProjector<TProjector, TStore>(name, source, create, configure, resolveStore);
        builder.Services.AddSingleton(new CassieSchemaRequirement(schemaName));

        if (resolveStore is null)
            builder.Services.TryAddScoped<TStore>();

        return builder;
    }
}
