using System.Collections.Generic;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;

namespace Portia.Accounts.Tests.Support;

sealed class PostgresTestDatabase(IContainer container, string connectionString) : IAsyncDisposable
{
    public string ConnectionString { get; } = connectionString;

    public static async ValueTask<PostgresTestDatabase> StartAsync(CancellationToken ct)
    {
        const int port = 5432;
        var password = Guid.NewGuid().ToString("N");
        var container = new ContainerBuilder("postgres@sha256:f9cf3e1f0066f0eb0c48707d864f0ac5941e9ff454a072077d97a4d278d07d73")
            .WithEnvironment("POSTGRES_PASSWORD", password)
            .WithPortBinding(port, true)
            .WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig ??= new HostConfig();
                parameters.HostConfig.PortBindings ??= new Dictionary<string, IList<PortBinding>>();
                parameters.HostConfig.PortBindings["5432/tcp"] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "" }];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready", "-h", "127.0.0.1", "-U", "postgres"))
            .Build();

        try
        {
            await container.StartAsync(ct);
            var settings = new NpgsqlConnectionStringBuilder
            {
                Host = container.Hostname,
                Port = container.GetMappedPublicPort(port),
                Database = "postgres",
                Username = "postgres",
                Password = password
            };
            return new PostgresTestDatabase(container, settings.ConnectionString);
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => container.DisposeAsync();

    public async ValueTask<string> CreateReadOnlyConnectionStringAsync(CancellationToken ct)
    {
        const string reader = "accounts_reader";
        var password = Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand($"""
            CREATE ROLE {reader} LOGIN PASSWORD '{password}';
            GRANT USAGE ON SCHEMA public TO {reader};
            ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT ON TABLES TO {reader};
            """, connection);
        _ = await command.ExecuteNonQueryAsync(ct);
        return new NpgsqlConnectionStringBuilder(ConnectionString) { Username = reader, Password = password }.ConnectionString;
    }
}
