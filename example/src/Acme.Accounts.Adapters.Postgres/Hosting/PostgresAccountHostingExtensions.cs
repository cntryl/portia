using System.Data.Common;
using Acme.Accounts.Adapters.Postgres.Features.Accounts.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Acme.Accounts.Adapters.Postgres.Hosting;

/// <summary>Supplies the Postgres adapters for the Accounts projection ports.</summary>
public static class PostgresAccountHostingExtensions
{
    /// <summary>Registers the PostgreSQL data source and the scoped repository under the Accounts projection ports it serves.</summary>
    public static PortiaBuilder AddPostgresAccountRepositories(this PortiaBuilder builder, string connectionString)
    {
        var services = builder.Services;
        services.TryAddKeyedSingleton<DbDataSource>(AccountsPortiaExtensions.ProjectorName,
            (_, _) => NpgsqlDataSource.Create(connectionString));
        services.TryAddScoped(provider => new PostgresAccountRepository(
            provider.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.ProjectorName)));
        return builder.ExposeProjectionStore<PostgresAccountRepository>(
            typeof(IAccountProjectionRepository), typeof(IAccountProjectionView));
    }
}
