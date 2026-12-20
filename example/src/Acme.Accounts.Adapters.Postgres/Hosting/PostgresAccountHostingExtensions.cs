using System.Data.Common;
using Acme.Accounts.Adapters.Postgres.Features.Accounts.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Acme.Accounts.Adapters.Postgres.Hosting;

/// <summary>Supplies the Postgres adapters for the Accounts projection ports.</summary>
public static class PostgresAccountHostingExtensions
{
    const string SchemaDependency = "accounts.postgres-schema";

    /// <summary>Registers the scoped repository, its ports, and schema initialization for workers.</summary>
    public static PortiaBuilder AddPostgresAccountRepositories(
        this PortiaBuilder builder,
        string connectionString,
        ProjectorIdentity? declaration = null
    )
    {
        builder.Services.TryAddKeyedSingleton<DbDataSource>(AccountsPortiaExtensions.BalanceProjection,
            (_, _) => NpgsqlDataSource.Create(connectionString));
        builder.Services.TryAddScoped(provider => new PostgresAccountRepository(
            provider.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.BalanceProjection), declaration));

        return builder.ConfigureWorker(SchemaDependency, _ =>
            builder.RequireDependency<PostgresProjectionDependency>(SchemaDependency,
                static (scope, ct) => PostgresAccountRepository.InitializeAsync(
                    scope.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.BalanceProjection), ct)));
    }

    sealed class PostgresProjectionDependency(IServiceProvider services) : IStartupDependency
    {
        public async ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct)
        {
            try
            {
                var source = services.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.BalanceProjection);
                await using var command = source.CreateCommand("SELECT 1");
                _ = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return StartupDependencyStatus.Ready;
            }
            catch (DbException error) when (error.IsTransient)
            {
                return StartupDependencyStatus.TemporarilyUnavailable;
            }
        }
    }
}
