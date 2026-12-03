using System.Globalization;
using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using global::Xunit;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing.Xunit;

/// <summary>An xUnit v3 assembly fixture that gives each test its own Cassie database.</summary>
/// <remarks>One in-memory Cassie server runs for the fixture's lifetime. Each test database is created
/// empty, initialized from the registered <c>AddCassieSchema</c> callbacks, and dropped on disposal, so
/// tests run in parallel without reset code.</remarks>
public abstract class CassieXunitFixture : IAsyncLifetime
{
    // Cassie rejects concurrent changes to its database catalog, so creating and dropping databases is serialized.
    readonly SemaphoreSlim _catalog = new(1, 1);
    IContainer? _cassie;
    CassieDataSource? _admin;
    string? _connectionString;

    /// <summary>Gets the server startup timeout.</summary>
    protected virtual TimeSpan Timeout => TimeSpan.FromMinutes(2);

    /// <summary>Gets the immutable Cassie image reference.</summary>
    protected virtual string CassieImage =>
        "ghcr.io/cntryl/cassie@sha256:b1c45d2d5d24f8362281f8880f4f20756ccd66debe5117973bf5c90e0f6b8eb9";

    /// <summary>Registers the services a database test resolves, using the test database's connection string.</summary>
    /// <param name="services">The test's service collection.</param>
    /// <param name="connectionString">The connection string of the test's own database.</param>
    protected abstract void ConfigureServices(IServiceCollection services, string connectionString);

    /// <summary>Starts the shared Cassie server.</summary>
    public async ValueTask InitializeAsync()
    {
        if (_cassie is not null)
            throw new InvalidOperationException("The fixture is already initialized.");

        var timeout = Timeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        var password = Guid.NewGuid().ToString("N");
        var cassie = new ContainerBuilder(CassieImage)
            .WithPortBinding(5432, true)
            .WithEnvironment("CASSIE_STORAGE_MODE", "memory")
            .WithEnvironment("CASSIE_ROOT_PASSWORD", password)
            .WithEnvironment("CASSIE_ALLOW_INSECURE_NON_LOOPBACK_LISTEN", "1")
            .WithCreateParameterModifier(parameters => ManagedServicePair.BindLoopback(parameters, "5432/tcp"))
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(5432))
            .Build();
        using var deadline = new CancellationTokenSource(timeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, deadline.Token);

        try
        {
            await cassie.StartAsync(cancellation.Token).ConfigureAwait(false);
            var connectionString = $"Host={cassie.Hostname};Port={cassie.GetMappedPublicPort(5432)};" +
                                   $"Username=root;Password={password};Database=postgres;SSL Mode=Disable";
            await ManagedServicePair.WaitForCassieAsync(connectionString, cancellation.Token).ConfigureAwait(false);
            _admin = new CassieDataSource(connectionString);
            _connectionString = connectionString;
            _cassie = cassie;
        }
        catch (Exception original)
        {
            try
            {
                await cassie.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                original.Data["Portia.CleanupException"] = cleanup;
            }

            if (deadline.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
                throw new TimeoutException("Cassie did not start within the fixture timeout.", original);

            throw;
        }
    }

    /// <summary>Creates a database for the current test and initializes its registered Cassie schemas.</summary>
    /// <param name="ct">Cancels creation; defaults to the current xUnit test's token.</param>
    /// <returns>The test database; dispose it when the test ends.</returns>
    public async ValueTask<CassieTestDatabase> CreateDatabaseAsync(CancellationToken ct = default)
    {
        _ = _admin ?? throw new InvalidOperationException("Initialize the fixture before creating a database.");
        var cancellation = ct.CanBeCanceled ? ct : TestContext.Current.CancellationToken;
        var name = "test_" + Guid.NewGuid().ToString("N");
        await CatalogAsync("CREATE DATABASE " + name, cancellation).ConfigureAwait(false);
        var connectionString = new CassieConnectionStringBuilder(_connectionString!) { Database = name }.ConnectionString;
        ServiceProvider? provider = null;

        try
        {
            var services = new ServiceCollection();
            ConfigureServices(services, connectionString);
            provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

            if (provider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(CassieProjectionDatabase)))
                await provider.InitializeCassieSchemasAsync(cancellation).ConfigureAwait(false);

            return new CassieTestDatabase(provider, connectionString, () => DropAsync(connectionString, name));
        }
        catch (Exception original)
        {
            try
            {
                if (provider is not null)
                    await provider.DisposeAsync().ConfigureAwait(false);

                await DropAsync(connectionString, name).ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                original.Data["Portia.CleanupException"] = cleanup;
            }

            throw;
        }
    }

    /// <summary>Stops the shared Cassie server.</summary>
    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        try
        {
            if (_admin is not null)
                await _admin.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_cassie is not null)
                await _cassie.DisposeAsync().ConfigureAwait(false);

            _catalog.Dispose();
        }
    }

    // Unique names already isolate each test, so a database that cannot be emptied is left for the
    // in-memory server to discard at fixture disposal.
    async ValueTask DropAsync(string connectionString, string name)
    {
        try
        {
            await using (var source = new CassieDataSource(connectionString))
            {
                foreach (var graph in await ListAsync(source,
                             "SELECT property_graph_schema, property_graph_name FROM information_schema.property_graphs").ConfigureAwait(false))
                    await ExecuteAsync(source, "DROP PROPERTY GRAPH " + graph, CancellationToken.None).ConfigureAwait(false);

                foreach (var table in await ListAsync(source,
                             "SELECT table_schema, table_name FROM information_schema.tables " +
                             "WHERE table_schema NOT IN ('pg_catalog', 'information_schema') AND table_type = 'BASE TABLE'").ConfigureAwait(false))
                    await ExecuteAsync(source, "DROP TABLE IF EXISTS " + table + " CASCADE", CancellationToken.None).ConfigureAwait(false);
            }

            await CatalogAsync("DROP DATABASE " + name, CancellationToken.None).ConfigureAwait(false);
        }
        catch (CassieException)
        {
        }
    }

    async ValueTask CatalogAsync(string sql, CancellationToken ct)
    {
        var admin = _admin ?? throw new InvalidOperationException("Initialize the fixture before creating a database.");
        await _catalog.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            await ExecuteAsync(admin, sql, ct).ConfigureAwait(false);
        }
        finally
        {
            _catalog.Release();
        }
    }

    static async ValueTask<List<string>> ListAsync(CassieDataSource source, string sql)
    {
        await using var connection = await source.OpenConnectionAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var names = new List<string>();

        while (await reader.ReadAsync().ConfigureAwait(false))
            names.Add(Quote(reader.GetString(0)) + "." + Quote(reader.GetString(1)));

        return names;
    }

    static string Quote(string identifier) =>
        string.Create(CultureInfo.InvariantCulture, $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"");

    static async ValueTask ExecuteAsync(CassieDataSource source, string sql, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>A test's own Cassie database and the services registered against it.</summary>
public sealed class CassieTestDatabase : IAsyncDisposable
{
    readonly ServiceProvider _services;
    readonly Func<ValueTask> _drop;
    int _disposed;

    internal CassieTestDatabase(ServiceProvider services, string connectionString, Func<ValueTask> drop)
    {
        _services = services;
        ConnectionString = connectionString;
        _drop = drop;
    }

    /// <summary>Gets the services registered by the fixture.</summary>
    public IServiceProvider Services => _services;

    /// <summary>Gets the connection string of this test's database.</summary>
    public string ConnectionString { get; }

    /// <summary>Disposes the services and drops the database.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            await _services.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await _drop().ConfigureAwait(false);
        }
    }
}
