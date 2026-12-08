using System.Data.Common;
using System.Linq;
using Acme.Accounts.Adapters.Cassie.Features.Accounts.Repositories;
using Acme.Accounts.Adapters.Cassie.Hosting;
using Acme.Accounts.Adapters.Fitz.Features.Accounts.Repositories;
using Acme.Accounts.Adapters.Fitz.Hosting;
using Acme.Accounts.Adapters.Postgres.Features.Accounts.Repositories;
using Acme.Accounts.Adapters.Postgres.Hosting;

namespace Acme.Accounts.Host.Persistence;

/// <summary>Registers the storage adapters for the Accounts hosts.</summary>
public static class AccountsStorage
{
    const string BalanceSnapshots = "accounts.balance-snapshot";
    const int FitzBalanceVerificationLimit = 8;

    /// <summary>Registers the account read and projection repositories on Portia's managed Fitz client.</summary>
    /// <param name="builder">The shared Portia application composition.</param>
    /// <param name="configuration">Application settings, including the projection route.</param>
    /// <returns>The same builder for further host composition.</returns>
    public static PortiaBuilder AddAccountsFitzStorage(this PortiaBuilder builder, IConfiguration configuration)
    {
        var route = configuration["Accounts:ProjectionRoute"] ?? "kv://portia/accounts/read-model";
        var identity = BalanceProjection(configuration["Accounts:ProjectionGeneration"]);
        builder.AddAccountStorage(identity, configuration.GetValue<bool>("Accounts:ShareBalanceReads"), FitzBalanceVerificationLimit);
        builder.Services.AddFitzAccountRepositories(route);
        builder.Services.TryAddScoped<IAccountProjectionRepository>(static scope => scope.GetRequiredService<FitzAccountRepository>());
        builder.Services.TryAddScoped<IAccountProjectionView>(static scope => scope.GetRequiredService<FitzAccountRepository>());
        return builder;
    }

    /// <summary>Registers account projections backed by the configured PostgreSQL data source.</summary>
    /// <param name="builder">The shared Portia application composition.</param>
    /// <param name="connectionString">The connection string for the Accounts projection database.</param>
    /// <param name="generation">The candidate generation this host reads or writes.</param>
    /// <param name="shareBalanceReads">Whether concurrent reads of the same projection snapshot share the load.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddAccountsPostgresStorage(
        this PortiaBuilder builder,
        string connectionString,
        string? generation = null,
        bool shareBalanceReads = false
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var identity = BalanceProjection(generation);
        builder.AddAccountStorage(identity, shareBalanceReads);
        builder.Services.AddPostgresAccountRepositories(connectionString);
        builder.Services.TryAddScoped<IAccountProjectionRepository>(static scope => scope.GetRequiredService<PostgresAccountRepository>());
        builder.Services.TryAddScoped<IAccountProjectionView>(static scope => scope.GetRequiredService<PostgresAccountRepository>());

        return builder.ConfigureWorker("accounts.postgres-schema", static services =>
            services.AddHostedService(static provider => new PostgresSchema(
                provider.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.ProjectorName))));
    }

    /// <summary>Registers the versioned Cassie balance projection for the configured Accounts tenant.</summary>
    public static PortiaBuilder AddAccountsCassieStorage(
        this PortiaBuilder builder,
        string connectionString,
        TenantId tenant,
        bool shareBalanceReads = false,
        bool readOnly = false
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var identity = CheckpointIdentity.ForVersion(AccountsPortiaExtensions.ProjectorName,
            EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea), CassieAccountRepository.SchemaVersion);
        builder.AddAccountStorage(identity, shareBalanceReads);
        builder.Services.AddCassieAccountRepositories(identity);
        builder.Services.TryAddScoped<IAccountProjectionRepository>(static scope => scope.GetRequiredService<CassieAccountRepository>());
        builder.Services.TryAddScoped<IAccountProjectionView>(static scope => scope.GetRequiredService<CassieAccountRepository>());
        builder.Services.TryAddScoped<IAccountBalanceDirectory>(static scope => scope.GetRequiredService<CassieAccountRepository>());
        return builder.AddCassie(connectionString, readOnly: readOnly);
    }

    /// <summary>Whether this composition supplies the balance directory read port.</summary>
    public static bool HasAccountBalanceDirectory(this PortiaBuilder builder) =>
        builder.Services.Any(static service => service.ServiceType == typeof(IAccountBalanceDirectory) && !service.IsKeyedService);

    sealed class PostgresSchema(DbDataSource source) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) =>
            PostgresAccountRepository.InitializeAsync(source, cancellationToken).AsTask();

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    static CheckpointIdentity BalanceProjection(string? generation) =>
        new(AccountsPortiaExtensions.ProjectorName, EventStreamPattern.ForTenant(AccountsPortiaExtensions.StreamArea), generation);

    static void AddAccountStorage(
        this PortiaBuilder builder,
        CheckpointIdentity identity,
        bool shareBalanceReads,
        int? verificationLimit = null
    )
    {
        var services = builder.Services;

        if (services.Any(static service => service.ServiceType == typeof(IAccountReadRepository) && !service.IsKeyedService))
            throw new InvalidOperationException($"{AccountsPortiaExtensions.ProjectorName} already has a registered read repository.");

        _ = builder.AddAccountProjection(identity);

        if (shareBalanceReads)
        {
            _ = builder.AddLocalReadCache<AccountSnapshotKey, Result<AccountProjectionEntry?>>(BalanceSnapshots,
                new LocalReadCacheOptions(sizeLimit: 1, pendingLimit: 4, maximumAge: TimeSpan.Zero),
                static (scope, key, ct) => scope.GetRequiredService<IAccountProjectionView>().ReadBalanceAsync(key.Identity, key.AccountId, ct));
        }

        if (verificationLimit is { } slots)
            services.AddKeyedSingleton<SemaphoreSlim>(BalanceSnapshots, (_, _) => new SemaphoreSlim(slots, slots));

        services.AddScoped(provider => new AccountProjectionReader(provider.GetRequiredService<IDomainEventReader>(),
            () => provider.GetRequiredService<IAccountProjectionView>(), provider.GetRequiredService<ProjectionFreshnessObserver>(), identity,
            provider.GetKeyedService<LocalReadCache<AccountSnapshotKey, Result<AccountProjectionEntry?>>>(BalanceSnapshots),
            provider.GetKeyedService<SemaphoreSlim>(BalanceSnapshots)));
        services.AddScoped<IAccountReadRepository>(static provider => provider.GetRequiredService<AccountProjectionReader>());
    }
}
