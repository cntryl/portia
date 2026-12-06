using System.Data.Common;
using System.Linq;
using Npgsql;

namespace Portia.Accounts.Host.Persistence;

/// <summary>Registers the storage adapters for the Accounts hosts.</summary>
public static class AccountsStorage
{
    const string BalanceSnapshots = "accounts.balance-snapshot";
    const int FitzBalanceVerificationLimit = 8;

    /// <summary>Registers the account read and projection repositories on Portia's managed Fitz client.</summary>
    /// <param name="builder">The shared Portia application composition.</param>
    /// <param name="configuration">Application settings, including the projection route.</param>
    /// <param name="projectBalances">Whether this host writes the projection.</param>
    /// <returns>The same builder for further host composition.</returns>
    public static PortiaBuilder AddAccountsFitzStorage(this PortiaBuilder builder, IConfiguration configuration, bool projectBalances = true)
    {
        var route = configuration["Accounts:ProjectionRoute"] ?? "kv://portia/accounts/read-model";
        var generation = configuration["Accounts:ProjectionGeneration"];
        return builder.AddAccountStorage(provider => new FitzAccountRepository(
            provider.GetRequiredService<IFitzClientAccessor>().Client.Kv, route), projectBalances, generation,
            configuration.GetValue<bool>("Accounts:ShareBalanceReads"), FitzBalanceVerificationLimit);
    }

    /// <summary>Registers account projections backed by the configured PostgreSQL data source.</summary>
    /// <param name="builder">The shared Portia application composition.</param>
    /// <param name="connectionString">The connection string for the Accounts projection database.</param>
    /// <param name="projectBalances">Whether this host writes the projection.</param>
    /// <param name="generation">The candidate generation this host reads or writes.</param>
    /// <param name="shareBalanceReads">Whether concurrent reads of the same projection snapshot share the load.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddAccountsPostgresStorage(
        this PortiaBuilder builder,
        string connectionString,
        bool projectBalances = true,
        string? generation = null,
        bool shareBalanceReads = false
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _ = builder.AddAccountStorage(static provider => new PostgresAccountRepository(
            provider.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.ProjectorName)), projectBalances, generation, shareBalanceReads);
        builder.Services.TryAddKeyedSingleton<DbDataSource>(AccountsPortiaExtensions.ProjectorName,
            (_, _) => NpgsqlDataSource.Create(connectionString));

        if (projectBalances)
        {
            builder.Services.AddHostedService(static provider => new PostgresSchema(
                provider.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.ProjectorName)));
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
        string? generation,
        bool shareBalanceReads,
        int? verificationLimit = null
    )
        where TRepository : class, IAccountProjectionView, IAccountProjectionRepository, IProjectionStore
    {
        // Validate the selected generation at composition for reader-only hosts too.
        _ = new CheckpointIdentity(AccountsPortiaExtensions.ProjectorName, EventStreamPattern.ForTenant(AccountsPortiaExtensions.StreamArea), generation);

        var services = builder.Services;

        if (services.Any(static service => service.ServiceType == typeof(IAccountReadRepository) && !service.IsKeyedService))
            throw new InvalidOperationException($"{AccountsPortiaExtensions.ProjectorName} already has a registered read repository.");

        if (projectBalances)
            _ = builder.AddAccountProjection<TRepository>(generation);

        if (shareBalanceReads)
        {
            _ = builder.AddLocalReadCache<AccountSnapshotKey, Result<AccountProjectionEntry?>>(BalanceSnapshots,
                new LocalReadCacheOptions(sizeLimit: 1, pendingLimit: 4, maximumAge: TimeSpan.Zero),
                static (scope, key, ct) => scope.GetRequiredService<TRepository>().ReadBalanceAsync(key.Identity, key.AccountId, ct));
        }

        if (verificationLimit is { } slots)
            services.AddKeyedSingleton<SemaphoreSlim>(BalanceSnapshots, (_, _) => new SemaphoreSlim(slots, slots));

        services.TryAddScoped(create);
        services.AddScoped(provider => new AccountProjectionReader(provider.GetRequiredService<IDomainEventReader>(),
            () => provider.GetRequiredService<TRepository>(), provider.GetRequiredService<ProjectionFreshnessObserver>(), generation,
            provider.GetKeyedService<LocalReadCache<AccountSnapshotKey, Result<AccountProjectionEntry?>>>(BalanceSnapshots),
            provider.GetKeyedService<SemaphoreSlim>(BalanceSnapshots)));
        services.AddScoped<IAccountReadRepository>(static provider => provider.GetRequiredService<AccountProjectionReader>());
        services.AddScoped<IFreshness<AccountLookup, AccountReadModel?>>(static provider => provider.GetRequiredService<AccountProjectionReader>());
        return builder;
    }
}
