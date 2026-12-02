using System.Runtime.ExceptionServices;
using Cntryl.Cassie;
using Cntryl.Cassie.Connection;

namespace Cntryl.Portia.Cassie.Testing;

/// <summary>Owns isolated Cassie schemas for a bounded number of parallel tests.</summary>
/// <remarks>Initialize the pool before tests start, on a server dedicated to the test run. The
/// application must initialize and reset every object it uses, including checkpoint tables and
/// graph data. Stop all workers and connections before returning a lease. Schema changes elsewhere
/// on the server may conflict with running tests.</remarks>
public sealed class CassieTestPool : IAsyncDisposable
{
    readonly CassieDataSource _admin;
    readonly TestResourcePool<CassieTestDatabase> _pool;
    readonly Func<CancellationToken, ValueTask> _invalidateServer;
    readonly object _gate = new();
    Task? _disposal;

    CassieTestPool(
        CassieDataSource admin,
        TestResourcePool<CassieTestDatabase> pool,
        Func<CancellationToken, ValueTask> invalidateServer
    )
    {
        _admin = admin;
        _pool = pool;
        _invalidateServer = invalidateServer;
    }

    /// <summary>Creates schemas sequentially and initializes each one before returning.</summary>
    /// <param name="connectionString">An administrative connection to a test-owned server.</param>
    /// <param name="capacity">Maximum simultaneously checked-out schemas.</param>
    /// <param name="initialize">Creates the application objects in each schema using its shared coordinator.</param>
    /// <param name="reset">Removes all application data before a schema is reused.</param>
    /// <param name="invalidateServer">Stops all server users and destroys the test-owned server when complete cleanup cannot be confirmed.</param>
    /// <param name="ct">Cancels initialization.</param>
    /// <returns>A pool whose schemas are removed on disposal.</returns>
    public static async Task<CassieTestPool> CreateAsync(
        string connectionString,
        int capacity,
        Func<CassieTestDatabase, CancellationToken, ValueTask> initialize,
        Func<CassieDataSource, CancellationToken, ValueTask> reset,
        Func<CancellationToken, ValueTask> invalidateServer,
        CancellationToken ct = default
    )
        => await CreateCoreAsync(connectionString, capacity, initialize, reset, invalidateServer, ExecuteAsync, ct)
            .ConfigureAwait(false);

    internal static async Task<CassieTestPool> CreateCoreAsync(
        string connectionString,
        int capacity,
        Func<CassieTestDatabase, CancellationToken, ValueTask> initialize,
        Func<CassieDataSource, CancellationToken, ValueTask> reset,
        Func<CancellationToken, ValueTask> invalidateServer,
        Func<CassieDataSource, string, CancellationToken, ValueTask> execute,
        CancellationToken ct
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentNullException.ThrowIfNull(initialize);
        ArgumentNullException.ThrowIfNull(reset);
        ArgumentNullException.ThrowIfNull(invalidateServer);
        ArgumentNullException.ThrowIfNull(execute);
        var admin = new CassieDataSource(connectionString);
        var databases = new List<CassieTestDatabase>();
        var creationOutcomeUnknown = false;

        try
        {
            for (var i = 0; i < capacity; i++)
            {
                var schema = "portia_test_" + Guid.NewGuid().ToString("N");
                var builder = new CassieConnectionStringBuilder(connectionString);
                builder.Options = (builder.Options + " -c search_path=" + schema).Trim();
                var database = new CassieTestDatabase(schema, new CassieDataSource(builder.ConnectionString));

                try
                {
                    await execute(admin, "CREATE SCHEMA " + schema, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    creationOutcomeUnknown = ex is not CassieException { SqlState: "42P06" };
                    Exception? cleanupFailure = null;

                    try
                    {
                        await database.SchemaCoordinator.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception cleanup)
                    {
                        cleanupFailure = cleanup;
                    }

                    try
                    {
                        await database.DataSource.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception cleanup)
                    {
                        cleanupFailure = cleanupFailure is null ? cleanup : new AggregateException(cleanupFailure, cleanup);
                    }

                    if (cleanupFailure is not null)
                        ex.Data["Portia.CleanupException"] = cleanupFailure;

                    var message = creationOutcomeUnknown
                        ? $"Could not confirm creation of test schema '{schema}'; the test-owned server must be invalidated."
                        : $"Test schema '{schema}' already exists and was not removed.";

                    if (ex is OperationCanceledException && ct.IsCancellationRequested)
                        throw new OperationCanceledException(message, ex, ct);

                    throw new InvalidOperationException(message, ex);
                }

                databases.Add(database);
                await initialize(database, ct).ConfigureAwait(false);
            }

            var pool = new TestResourcePool<CassieTestDatabase>(databases,
                (database, token) => reset(database.DataSource, token),
                database => DropAsync(admin, database, execute));
            return new CassieTestPool(admin, pool, invalidateServer);
        }
        catch (Exception initializationFailure)
        {
            var errors = new List<Exception> { initializationFailure };

            foreach (var database in databases)
            {
                try
                {
                    await DropAsync(admin, database, execute).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }

            try
            {
                await admin.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }

            if (creationOutcomeUnknown || errors.Count > 1)
            {
                try
                {
                    await invalidateServer(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors.Add(new InvalidOperationException(
                        "The test-owned Cassie server could not be invalidated after an uncertain schema creation; do not reuse it.", ex));
                }
            }

            if (errors.Count > 1)
                throw new AggregateException("Cassie fixture initialization and cleanup failed.", errors);

            throw;
        }
    }

    /// <summary>Rents an initialized schema until the returned lease is disposed.</summary>
    /// <param name="ct">Cancels the wait for a schema.</param>
    /// <returns>An exclusive schema lease.</returns>
    public ValueTask<TestResourceLease<CassieTestDatabase>> RentAsync(CancellationToken ct = default) => _pool.RentAsync(ct);

    /// <summary>Waits for all leases and removes the owned schemas.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    async Task DisposeCoreAsync()
    {
        Exception? failure = null;

        try
        {
            await _pool.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            await _admin.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception cleanup)
        {
            if (failure is null)
                failure = cleanup;
            else
                failure.Data["Portia.CleanupException"] = cleanup;
        }

        if (failure is not null)
        {
            try
            {
                await _invalidateServer(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                failure.Data["Portia.ServerInvalidationException"] = cleanup;
            }

            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    static async ValueTask DropAsync(
        CassieDataSource admin,
        CassieTestDatabase database,
        Func<CassieDataSource, string, CancellationToken, ValueTask> execute
    )
    {
        Exception? failure = null;

        try
        {
            await database.SchemaCoordinator.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            await database.DataSource.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = failure is null ? ex : new AggregateException(failure, ex);
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();

        await execute(admin, "DROP SCHEMA " + database.Schema + " CASCADE", CancellationToken.None).ConfigureAwait(false);
    }

    static async ValueTask ExecuteAsync(CassieDataSource source, string sql, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>One isolated schema and its schema-scoped data source.</summary>
public sealed class CassieTestDatabase
{
    internal CassieTestDatabase(string schema, CassieDataSource dataSource)
    {
        Schema = schema;
        DataSource = dataSource;
    }

    /// <summary>Gets the generated schema identifier.</summary>
    public string Schema { get; }

    /// <summary>Gets a data source whose search path is this schema.</summary>
    public CassieDataSource DataSource { get; }

    /// <summary>Gets the schema coordinator to register in every host using this database.</summary>
    public CassieSchemaInitializationCoordinator SchemaCoordinator { get; } = new();
}
