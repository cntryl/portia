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

    /// <summary>Registers an unversioned Cassie repository and the application port for one projector.</summary>
    /// <typeparam name="TPort">The provider-neutral port consumed by the projector or query.</typeparam>
    /// <typeparam name="TRepository">The scoped Cassie repository implementing the port.</typeparam>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="name">The projector and checkpoint name served by the repository.</param>
    /// <param name="schemaName">The application-owned schema required by the projector.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassieProjectionStore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPort,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRepository>(
        this PortiaBuilder builder,
        string name,
        string schemaName
    )
        where TPort : class
        where TRepository : CassieProjectionRepository, TPort
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);
        builder.AddProjectionStore<TPort, TRepository>(name);
        builder.Services.AddSingleton(new CassieSchemaRequirement(schemaName));
        return builder;
    }

    /// <summary>Registers a versioned Cassie repository and derives its projector name and version.</summary>
    /// <typeparam name="TPort">The provider-neutral port consumed by the projector or query.</typeparam>
    /// <typeparam name="TRepository">The scoped Cassie repository implementing the port.</typeparam>
    /// <param name="builder">The application's Portia composition.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassieProjectionStore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPort,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRepository>(
        this PortiaBuilder builder
    )
        where TPort : class
        where TRepository : CassieProjectionRepository, TPort, ICassieVersionedProjectionRepository
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddCassieProjectionStore<TPort, TRepository>(null);
    }

    /// <summary>Registers a versioned Cassie repository and an additional application schema dependency.</summary>
    /// <typeparam name="TPort">The provider-neutral port consumed by the projector or query.</typeparam>
    /// <typeparam name="TRepository">The scoped Cassie repository implementing the port.</typeparam>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="schemaName">The non-versioned application schema required alongside the owned model tables.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassieProjectionStore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPort,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRepository>(
        this PortiaBuilder builder,
        string? schemaName
    )
        where TPort : class
        where TRepository : CassieProjectionRepository, TPort, ICassieVersionedProjectionRepository
    {
        ArgumentNullException.ThrowIfNull(builder);
        var declared = TRepository.ProjectionVersion;
        ArgumentNullException.ThrowIfNull(declared);
        builder.AddProjectionStore<TPort, TRepository>(declared.ComponentName, declared.Version);

        if (schemaName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);
            builder.Services.AddSingleton(new CassieSchemaRequirement(schemaName));
        }

        return builder;
    }
}
