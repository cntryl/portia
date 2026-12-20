using Acme.Accounts.Core.Features.Transactions.Ports;
using System.Collections.Generic;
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
        var generation = configuration.GetValue<long?>("Accounts:ProjectionGeneration");
        var identity = AccountsPortiaExtensions.BalanceProjection.ForVersion(AccountsPortiaExtensions.BalanceVersion,
            generation: generation);
        builder.AddAccountStorage(identity, configuration.GetValue<bool>("Accounts:ShareBalanceReads"), FitzBalanceVerificationLimit);
        _ = builder.Services.AddFitzAccountRepositories(route, identity);
        return ExposeProjection<FitzAccountRepository>(builder);
    }

    /// <summary>Registers account projections backed by the configured PostgreSQL data source.</summary>
    /// <param name="builder">The shared Portia application composition.</param>
    /// <param name="connectionString">The connection string for the Accounts projection database.</param>
    /// <param name="generation">The ordered generation a worker on this host builds. Queries follow publication.</param>
    /// <param name="shareBalanceReads">Whether concurrent reads of the same projection snapshot share the load.</param>
    /// <returns>The same builder for further composition.</returns>
    public static PortiaBuilder AddAccountsPostgresStorage(
        this PortiaBuilder builder,
        string connectionString,
        long? generation = null,
        bool shareBalanceReads = false
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var identity = AccountsPortiaExtensions.BalanceProjection.ForVersion(AccountsPortiaExtensions.BalanceVersion,
            generation: generation);
        builder.AddAccountStorage(identity, shareBalanceReads);
        _ = builder.AddPostgresAccountRepositories(connectionString, identity);
        return ExposeProjection<PostgresAccountRepository>(builder);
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
        var identity = AccountsPortiaExtensions.BalanceProjection.BindTenant(tenant).ForVersion(AccountsPortiaExtensions.BalanceVersion, ProjectionRebuildStrategy.InPlace);
        builder.AddAccountStorage(identity, shareBalanceReads);
        _ = builder.Services.AddCassieAccountRepositories(identity);
        return ExposeProjection<CassieAccountRepository>(builder, includeDirectory: true)
            .AddCassie(connectionString, readOnly: readOnly);
    }

    /// <summary>Whether this composition supplies the balance directory read port.</summary>
    public static bool HasAccountBalanceDirectory(this PortiaBuilder builder) => builder.HasPort<IAccountBalanceDirectory>();

    static PortiaBuilder ExposeProjection<TStore>(PortiaBuilder builder, bool includeDirectory = false)
        where TStore : class, IProjectionStore
    {
        var ports = new List<Type>();

        if (!builder.HasPort<IAccountProjectionRepository>())
            ports.Add(typeof(IAccountProjectionRepository));

        if (!builder.HasPort<IAccountProjectionView>())
            ports.Add(typeof(IAccountProjectionView));

        if (includeDirectory && !builder.HasPort<IAccountBalanceDirectory>())
            ports.Add(typeof(IAccountBalanceDirectory));

        return builder.ExposeProjectionStore<TStore>([.. ports]);
    }

    static void AddAccountStorage(
        this PortiaBuilder builder,
        ProjectorIdentity identity,
        bool shareBalanceReads,
        int? verificationLimit = null
    )
    {
        var services = builder.Services;

        if (builder.HasPort<IAccountReadRepository>())
            throw new InvalidOperationException($"{AccountsPortiaExtensions.BalanceProjection.Name} already has a registered read repository.");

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
        services.AddScoped<IPostingPeriodHint>(static provider => provider.GetRequiredService<AccountProjectionReader>());
    }
}
