using Cntryl.Cassie;
using Cntryl.Cassie.Connection;

namespace Cntryl.Portia.Testing;

sealed class CassieTestCatalog(string connectionString, TimeSpan timeout) : IAsyncDisposable
{
    // Cassie serializes database catalog writes. Coordinate even when fixtures attach to the same CI server.
    static readonly SemaphoreSlim Catalog = new(1, 1);
    readonly CassieDataSource _admin = new(connectionString);

    internal async ValueTask<CassieDatabaseLease> CreateAsync(CancellationToken ct)
    {
        var name = "test_" + Guid.NewGuid().ToString("N");
        var database = new CassieConnectionStringBuilder(connectionString) { Database = name, Pooling = false }.ConnectionString;
        await Catalog.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                // Once sent, await the catalog command independently of the caller's cancellation.
                using var deadline = new CancellationTokenSource(timeout);
                await ExecuteAsync(_admin, "CREATE DATABASE " + name, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception create)
            {
                List<Exception> failures =
                [
                    new InvalidOperationException($"Cassie did not confirm creation of test database '{name}'.", create)
                ];
                await TestCleanup.DisposeAsync(new CassieDatabaseLease(database, () => DropUnderLockAsync(database, name)), failures)
                    .ConfigureAwait(false);
                throw new AggregateException($"Cassie test database creation failed for '{name}'.", failures);
            }

            return new CassieDatabaseLease(database, () => DropAsync(database, name));
        }
        finally
        {
            Catalog.Release();
        }
    }

    async ValueTask DropAsync(string database, string name)
    {
        using var deadline = new CancellationTokenSource(timeout);

        try
        {
            await Catalog.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            throw new TimeoutException($"Cassie cleanup could not acquire the catalog for test database '{name}'.", error);
        }


        try
        {
            await DropUnderLockAsync(database, name).ConfigureAwait(false);
        }
        finally
        {
            Catalog.Release();
        }
    }

    async ValueTask DropUnderLockAsync(string database, string name)
    {
        using var deadline = new CancellationTokenSource(timeout);
        var ct = deadline.Token;

        try
        {
            if (await ExistsAsync(name, ct).ConfigureAwait(false))
            {
                await using (var source = new CassieDataSource(database))
                await using (var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false))
                {
                    foreach (var graph in await ListAsync(connection,
                                 "SELECT property_graph_schema, property_graph_name FROM information_schema.property_graphs", ct)
                                 .ConfigureAwait(false))
                    {
                        await ExecuteAsync(connection, "DROP PROPERTY GRAPH " + graph, ct).ConfigureAwait(false);
                    }

                    foreach (var table in await ListAsync(connection,
                                 "SELECT table_schema, table_name FROM information_schema.tables " +
                                 "WHERE table_schema NOT IN ('pg_catalog', 'information_schema') AND table_type = 'BASE TABLE'", ct)
                                 .ConfigureAwait(false))
                    {
                        await ExecuteAsync(connection, "DROP TABLE IF EXISTS " + table + " CASCADE", ct).ConfigureAwait(false);
                    }
                }

                await DropEmptyDatabaseAsync(name, ct).ConfigureAwait(false);
            }

            if (await ExistsAsync(name, ct).ConfigureAwait(false))
                throw new InvalidOperationException("The database is still present in the catalog.");
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"Cassie did not confirm cleanup of test database '{name}'.", error);
        }
    }

    async ValueTask DropEmptyDatabaseAsync(string name, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await ExecuteAsync(_admin, "DROP DATABASE " + name, ct).ConfigureAwait(false);
                return;
            }
            catch (CassieException error) when (error.SqlState == "55P03")
            {
                // Cassie rejected DROP because deferred schema cleanup is still running.
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
            }
        }
    }

    async ValueTask<bool> ExistsAsync(string name, CancellationToken ct)
    {
        await using var connection = await _admin.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT datname FROM pg_database WHERE datname = '" + name + "'";
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is string;
    }

    static async ValueTask<List<string>> ListAsync(CassieConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var names = new List<string>();

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            names.Add(Quote(reader.GetString(0)) + "." + Quote(reader.GetString(1)));

        return names;
    }

    static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    static async ValueTask ExecuteAsync(CassieDataSource source, string sql, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, sql, ct).ConfigureAwait(false);
    }

    static async ValueTask ExecuteAsync(CassieConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _admin.DisposeAsync();
}

sealed class CassieDatabaseLease(string connectionString, Func<ValueTask> drop) : IAsyncDisposable
{
    internal string ConnectionString => connectionString;

    public ValueTask DisposeAsync() => drop();
}
