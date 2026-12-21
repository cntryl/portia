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
    /// <param name="readOnly">Verifies pre-provisioned metadata without writing or initializing application schemas.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassie(
        this PortiaBuilder builder,
        string connectionString,
        string checkpointTable = CassiePasswordProviderOptions.DefaultCheckpointTable,
        CassieProjectionWritePolicy writePolicy = CassieProjectionWritePolicy.CassieDefault,
        bool readOnly = false
    ) => RegisterCassie(builder, connectionString, checkpointTable, writePolicy, null, readOnly);

    /// <summary>Registers Cassie projections with a password supplied on each new physical connection.</summary>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="options">The passwordless connection settings and host callback.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassie(this PortiaBuilder builder, CassiePasswordProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.PasswordProvider);
        return RegisterCassie(builder, options.ConnectionString, options.CheckpointTable, options.WritePolicy, options.PasswordProvider, options.ReadOnly);
    }

    static PortiaBuilder RegisterCassie(
        PortiaBuilder builder,
        string connectionString,
        string checkpointTable,
        CassieProjectionWritePolicy writePolicy,
        Func<IServiceProvider, CancellationToken, ValueTask<string>>? passwordProvider,
        bool readOnly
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

        CassieConnectionStringBuilder pool = [with(connectionString)];
        builder.Services.AddSingleton(new CapacityClassifier(static (error, _) =>
            error is Cntryl.Cassie.CassieException { SqlState: "53300" } ? WorkerAdmission.Projections : null,
            pool.Pooling ? pool.MaxPoolSize : null, Dependency: WorkerAdmission.Projections));
        builder.Services.AddSingleton(provider =>
        {
            var clock = provider.GetService<TimeProvider>() ?? TimeProvider.System;
            return passwordProvider is null
                ? new CassieDataSource(connectionString, clock)
                : new CassieDataSource(connectionString, clock, token => passwordProvider(provider, token));
        });
        builder.Services.AddSingleton(sp =>
            new CassieProjectionDatabase(sp.GetRequiredService<CassieDataSource>(), checkpointTable, writePolicy, readOnly));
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

    /// <summary>Registers versioned Cassie startup DDL with a fenced preparation receipt.</summary>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="name">The stable name of the owned table or schema group in this database.</param>
    /// <param name="version">The positive schema version to prepare or observe.</param>
    /// <param name="prepare">Prepares only the declared schema through commands on the supplied transaction.</param>
    /// <param name="dependencies">Schema registrations that must prepare first.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddCassieSchema(
        this PortiaBuilder builder,
        string name,
        long version,
        Func<CassieProjectionSchema, CancellationToken, ValueTask> prepare,
        params string[] dependencies
    )
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentNullException.ThrowIfNull(dependencies);

        foreach (var dependency in dependencies)
            ArgumentException.ThrowIfNullOrWhiteSpace(dependency);

        builder.Services.AddSingleton(new CassieSchemaRegistration(name, null, [.. dependencies],
            new CassieManagedSchema(version, prepare)));
        return builder;
    }

    /// <summary>Requires a declared application-owned schema during Cassie startup.</summary>
    /// <param name="builder">The application's Portia composition.</param>
    /// <param name="name">The application-owned schema registration name.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder RequireCassieSchema(this PortiaBuilder builder, string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (!builder.Services.Any(service => service.ImplementationInstance is CassieSchemaRequirement existing
                                             && existing.Name == name))
        {
            builder.Services.AddSingleton(new CassieSchemaRequirement(name));
        }

        return builder;
    }
}
