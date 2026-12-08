using System.Data.Common;
using Acme.Accounts.Adapters.Postgres.Features.Accounts.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Acme.Accounts.Adapters.Postgres.Hosting;

/// <summary>Supplies the Postgres adapters for the Accounts projection ports.</summary>
public static class PostgresAccountHostingExtensions
{
    /// <summary>Registers the scoped PostgreSQL repository and its data source.</summary>
    public static IServiceCollection AddPostgresAccountRepositories(this IServiceCollection services, string connectionString)
    {
        services.TryAddKeyedSingleton<DbDataSource>(AccountsPortiaExtensions.ProjectorName,
            (_, _) => NpgsqlDataSource.Create(connectionString));
        services.TryAddScoped(provider => new PostgresAccountRepository(
            provider.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.ProjectorName)));
        return services;
    }
}
