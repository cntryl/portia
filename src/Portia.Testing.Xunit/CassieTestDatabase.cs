using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing;

/// <summary>A test's own Cassie database and scoped repository services.</summary>
public sealed class CassieTestDatabase : IAsyncDisposable
{
    readonly ServiceProvider _provider;
    readonly AsyncServiceScope _scope;
    readonly CassieDatabaseLease _database;
    readonly IAsyncDisposable _permit;
    readonly Lock _gate = new();
    Task? _disposal;

    internal CassieTestDatabase(ServiceProvider provider, AsyncServiceScope scope, CassieDatabaseLease database, IAsyncDisposable permit)
    {
        _provider = provider;
        _scope = scope;
        _database = database;
        _permit = permit;
    }

    /// <summary>Gets the services registered for this database in the test's scope.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    /// <summary>Gets the connection string of this test's database.</summary>
    public string ConnectionString => _database.ConnectionString;

    /// <summary>Disposes the scoped services and drops the database, reporting cleanup failures.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    async Task DisposeCoreAsync()
    {
        await Task.Yield();
        List<Exception> failures = [];

        try
        {
            await _scope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }


        await TestCleanup.DisposeAsync(_provider, failures).ConfigureAwait(false);
        await TestCleanup.DisposeAsync(_database, failures).ConfigureAwait(false);
        await _permit.DisposeAsync().ConfigureAwait(false);
        TestCleanup.ThrowIfFailed(failures);
    }
}
