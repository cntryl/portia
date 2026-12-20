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
    public static PortiaBuilder AddPostgresAccountRepositories(this PortiaBuilder builder, string connectionString)
    {
        builder.Services.TryAddKeyedSingleton<DbDataSource>(AccountsPortiaExtensions.ProjectorName,
            (_, _) => NpgsqlDataSource.Create(connectionString));
        builder.Services.TryAddScoped(static provider => new PostgresAccountRepository(
            provider.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.ProjectorName)));

        return builder.ConfigureWorker(SchemaDependency, _ =>
            builder.RequireDependency<PostgresProjectionDependency>(SchemaDependency,
                static (scope, ct) => PostgresAccountRepository.InitializeAsync(
                    scope.GetRequiredKeyedService<DbDataSource>(AccountsPortiaExtensions.ProjectorName), ct)));
    }

    sealed class PostgresProjectionDependency(
        [FromKeyedServices(AccountsPortiaExtensions.ProjectorName)] DbDataSource source
    ) : IStartupDependency
    {
        public async ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct)
        {
            try
            {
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
