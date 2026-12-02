using System.Runtime.ExceptionServices;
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
    readonly object _gate = new();
    Task? _disposal;

    CassieTestPool(CassieDataSource admin, TestResourcePool<CassieTestDatabase> pool)
    {
        _admin = admin;
        _pool = pool;
    }

    /// <summary>Creates schemas sequentially and initializes each one before returning.</summary>
    /// <param name="connectionString">An administrative connection to a test-owned server.</param>
    /// <param name="capacity">Maximum simultaneously checked-out schemas.</param>
    /// <param name="initialize">Creates the application objects in each schema.</param>
    /// <param name="reset">Removes all application data before a schema is reused.</param>
    /// <param name="ct">Cancels initialization.</param>
    /// <returns>A pool whose schemas are removed on disposal.</returns>
    public static async Task<CassieTestPool> CreateAsync(
        string connectionString,
        int capacity,
        Func<CassieDataSource, CancellationToken, ValueTask> initialize,
        Func<CassieDataSource, CancellationToken, ValueTask> reset,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentNullException.ThrowIfNull(initialize);
        ArgumentNullException.ThrowIfNull(reset);
        var admin = new CassieDataSource(connectionString);
        var databases = new List<CassieTestDatabase>();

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
                    await ExecuteAsync(admin, "CREATE SCHEMA " + schema, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    try
                    {
                        await database.DataSource.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception cleanup)
                    {
                        ex.Data["Portia.CleanupException"] = cleanup;
                    }

                    var message = $"Could not confirm creation of test schema '{schema}'; its outcome may be unknown.";

                    if (ex is OperationCanceledException && ct.IsCancellationRequested)
                        throw new OperationCanceledException(message, ex, ct);

                    throw new InvalidOperationException(message, ex);
                }

                databases.Add(database);
                await initialize(database.DataSource, ct).ConfigureAwait(false);
            }

            var pool = new TestResourcePool<CassieTestDatabase>(databases,
                (database, token) => reset(database.DataSource, token),
                database => DropAsync(admin, database));
            return new CassieTestPool(admin, pool);
        }
        catch (Exception initializationFailure)
        {
            var errors = new List<Exception> { initializationFailure };

            foreach (var database in databases)
            {
                try
                {
                    await DropAsync(admin, database).ConfigureAwait(false);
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
        catch (Exception cleanup) when (failure is not null)
        {
            failure.Data["Portia.CleanupException"] = cleanup;
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    static async ValueTask DropAsync(CassieDataSource admin, CassieTestDatabase database)
    {
        await database.DataSource.DisposeAsync().ConfigureAwait(false);
        await ExecuteAsync(admin, "DROP SCHEMA " + database.Schema + " CASCADE", CancellationToken.None).ConfigureAwait(false);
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
}
