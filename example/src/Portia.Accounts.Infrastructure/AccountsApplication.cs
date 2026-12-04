using System.Data.Common;
using System.Linq;
using Npgsql;

namespace Portia.Accounts;

/// <summary>Registers the storage adapters for the Accounts hosts.</summary>
public static class AccountsStorage
{
    /// <summary>Registers the account read and projection repositories on the registered Fitz KV client.</summary>
    /// <param name="builder">The shared Portia application composition.</param>
    /// <param name="configuration">Application settings, including the projection route.</param>
    /// <param name="projectBalances">Whether this host writes the projection.</param>
    /// <returns>The same builder for further host composition.</returns>
    public static PortiaBuilder AddAccountsFitzStorage(this PortiaBuilder builder, IConfiguration configuration, bool projectBalances = true)
    {
        var route = configuration["Accounts:ProjectionRoute"] ?? "kv://portia/accounts/read-model";
        var generation = configuration["Accounts:ProjectionGeneration"];
        return builder.AddAccountStorage(provider => new FitzAccountRepository(
            provider.GetRequiredService<IKvClient>(), route), projectBalances, generation);
    }

    /// <summary>Registers account projections backed by the configured PostgreSQL data source.</summary>
    /// <param name="builder">The shared Portia application composition.</param>
    /// <param name="connectionString">The connection string for the Accounts projection database.</param>
    /// <param name="projectBalances">Whether this host writes the projection.</param>
    /// <param name="generation">The candidate generation this host reads or writes.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddAccountsPostgresStorage(
        this PortiaBuilder builder,
        string connectionString,
        bool projectBalances = true,
        string? generation = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _ = builder.AddAccountStorage(static provider => new PostgresAccountRepository(
            provider.GetRequiredKeyedService<DbDataSource>(AccountFeature.ProjectorName)), projectBalances, generation);
        builder.Services.TryAddKeyedSingleton<DbDataSource>(AccountFeature.ProjectorName,
            (_, _) => NpgsqlDataSource.Create(connectionString));

        if (projectBalances)
        {
            builder.Services.AddHostedService(static provider => new PostgresSchema(
                provider.GetRequiredKeyedService<DbDataSource>(AccountFeature.ProjectorName)));
        }

        return builder;
    }

    sealed class PostgresSchema(DbDataSource source) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) =>
            PostgresAccountRepository.InitializeAsync(source, cancellationToken).AsTask();

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    static PortiaBuilder AddAccountStorage<TRepository>(
        this PortiaBuilder builder,
        Func<IServiceProvider, TRepository> create,
        bool projectBalances,
        string? generation
    )
        where TRepository : class, IAccountProjectionView, IAccountProjectionRepository, IProjectionStore
    {
        // Validate the selected generation at composition for reader-only hosts too.
        _ = new CheckpointIdentity(AccountFeature.ProjectorName, EventStreamPattern.ForTenant(AccountFeature.StreamArea), generation);

        var services = builder.Services;

        if (services.Any(static service => service.ServiceType == typeof(IAccountReadRepository) && !service.IsKeyedService))
            throw new InvalidOperationException($"{AccountFeature.ProjectorName} already has a registered read repository.");

        if (projectBalances)
            _ = builder.AddAccountProjection<TRepository>(generation);

        services.TryAddScoped(create);
        services.TryAddScoped(static provider => new AccountEventSource(provider.GetRequiredService<IDomainEventReader>()));
        services.AddScoped<IAccountReadRepository>(provider => new AccountProjectionReader(
            provider.GetRequiredService<AccountEventSource>(), provider.GetRequiredService<TRepository>(), generation));
        return builder;
    }
}

/// <summary>Central application setup reused by the API and worker hosts.</summary>
public static class AccountsApplication
{
    /// <summary>Registers shared services, account feature composition, and the Fitz client.</summary>
    /// <param name="services">Host services.</param>
    /// <param name="configuration">Application configuration.</param>
    /// <param name="environment">Host environment.</param>
    /// <param name="projectBalances">Whether this host writes the balance projection.</param>
    /// <returns>The configured Portia builder.</returns>
    public static PortiaBuilder AddAccountsApplication(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        bool projectBalances
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var configured = configuration["Accounts:Tenant"];

        if (string.IsNullOrWhiteSpace(configured))
        {
            if (!environment.IsDevelopment())
            {
                throw new InvalidOperationException(
                    "Configuration value 'Accounts:Tenant' is required outside Development.");
            }

            configured = "demo";
        }

        var application = services.AddPortia().AddAccountsFeature(new TenantId(configured), configuration);
        services.TryAddScoped(static provider => new AccountEventSource(provider.GetRequiredService<IDomainEventReader>(),
            static error => FitzAccountRepository.IsUnavailable(error)
                ? RequestError.Unavailable("The account event source is temporarily unavailable.")
                : null));

        _ = configuration["Accounts:ProjectionProvider"] switch
        {
            null or "Fitz" => application.AddAccountsFitzStorage(configuration, projectBalances),
            "Postgres" => application.AddAccountsPostgresStorage(configuration.GetConnectionString("AccountsProjection")
                ?? throw new InvalidOperationException("Configuration value 'ConnectionStrings:AccountsProjection' is required."),
                projectBalances, configuration["Accounts:ProjectionGeneration"]),
            var provider => throw new InvalidOperationException($"Unsupported Accounts projection provider '{provider}'.")
        };

        return application.AddFitz(configuration.GetSection("Fitz"), fitz => fitz.DisableRequestWorkers());
    }
}
