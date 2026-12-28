using Cntryl.Cassie;
using Cntryl.Cassie.Connection;

namespace Cntryl.Portia.Testing;

/// <summary>A dedicated Cassie server owned by a test.</summary>
public sealed class CassieTestServer : IAsyncDisposable
{
    const int Port = 5432;
    readonly string _password = Guid.NewGuid().ToString("N");
    readonly ManagedTestContainer _container;
    readonly TimeSpan _timeout;

    internal CassieTestServer(TestContainerImage image, string fixtureId, bool persistent, TimeSpan timeout)
    {
        _timeout = timeout;
        _container = new ManagedTestContainer(ManagedTestContainer.Builder(image, fixtureId, Port)
            .WithEnvironment("CASSIE_STORAGE_MODE", persistent ? "local" : "memory")
            .WithEnvironment("CASSIE_STORAGE_PATH", "/data/cassie")
            .WithEnvironment("CASSIE_ROOT_PASSWORD", _password)
            .WithEnvironment("CASSIE_ALLOW_INSECURE_NON_LOOPBACK_LISTEN", "1")
            .Build(), image, Port);
    }

    /// <summary>Gets the connection string for the server's default database.</summary>
    public string ConnectionString =>
        $"Host={_container.EndpointHost};Port={_container.EndpointPort};Username=root;Password={_password};Database=postgres;SSL Mode=Disable";

    internal Task StartAsync(bool restartable, CancellationToken ct) => _container.StartAsync(restartable, ct);

    internal static async ValueTask WaitForReadyAsync(string connectionString, CancellationToken ct)
    {
        await using var source = new CassieDataSource(connectionString);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1";
                _ = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (CassieException error) when (error.SqlState?.StartsWith("28", StringComparison.Ordinal) == true)
            {
                throw new InvalidOperationException("Cassie rejected the test fixture's authentication.", error);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Cassie did not become ready; the last connection error is attached.", error, ct);
                }
            }
        }
    }

    /// <summary>Restarts the server and waits for it to accept connections at the same address.</summary>
    public ValueTask RestartAsync(CancellationToken ct = default) =>
        _container.RestartAsync(token => WaitForReadyAsync(ConnectionString, token), _timeout, ct);

    /// <summary>Stops the server and removes its container.</summary>
    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
