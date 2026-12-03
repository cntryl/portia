using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Cntryl.Portia.Testing;

sealed class ManagedTestContainer(IContainer container, int port) : IAsyncDisposable
{
    TestPortForwarder? _forwarder;

    internal int EndpointPort => _forwarder?.Port ?? container.GetMappedPublicPort(port);
    internal string EndpointHost => _forwarder is null ? container.Hostname : "127.0.0.1";

    internal static ManagedTestContainer Cassie(string image, string fixtureId, string password, bool persistent) =>
        new(Builder(image, fixtureId, 5432)
            .WithEnvironment("CASSIE_STORAGE_MODE", persistent ? "local" : "memory")
            .WithEnvironment("CASSIE_STORAGE_PATH", "/data/cassie")
            .WithEnvironment("CASSIE_ROOT_PASSWORD", password)
            .WithEnvironment("CASSIE_ALLOW_INSECURE_NON_LOOPBACK_LISTEN", "1")
            .Build(), 5432);

    internal static ManagedTestContainer Fitz(string image, string fixtureId) =>
        new(Builder(image, fixtureId, 4090)
            .WithEnvironment("FITZ_ADMIN_AUTH_MODE", "open")
            .WithEnvironment("FITZ_AUTH_REQUIRED", "false")
            .WithEnvironment("FITZ_HTTP_PORT", "4090")
            .WithEnvironment("FITZ_STORAGE_MODE", "local")
            .WithEnvironment("FITZ_STORAGE_PATH", "/tmp/fitz")
            .WithEnvironment("FITZ_TCP_ENABLED", "false")
            .Build(), 4090);

    static ContainerBuilder Builder(string image, string fixtureId, int port) =>
        new ContainerBuilder(image)
            .WithLabel("cntryl.portia.fixture", fixtureId)
            .WithPortBinding(port, true)
            .WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig ??= new HostConfig();
                parameters.HostConfig.PortBindings ??= new Dictionary<string, IList<PortBinding>>(StringComparer.Ordinal);
                parameters.HostConfig.PortBindings[$"{port}/tcp"] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "" }];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(port));

    internal async Task StartAsync(bool restartable, CancellationToken ct)
    {
        await container.StartAsync(ct).ConfigureAwait(false);

        if (restartable)
            _forwarder = new TestPortForwarder(container.GetMappedPublicPort(port));
    }

    internal async Task RestartAsync(CancellationToken ct)
    {
        await container.StopAsync(ct).ConfigureAwait(false);
        await container.StartAsync(ct).ConfigureAwait(false);
        _forwarder!.Retarget(container.GetMappedPublicPort(port));
    }

    internal string CassieConnectionString(string password) =>
        $"Host={EndpointHost};Port={EndpointPort};Username=root;Password={password};Database=postgres;SSL Mode=Disable";

    internal Uri FitzEndpoint => new($"ws://{EndpointHost}:{EndpointPort}/ws");

    internal static async ValueTask WaitForFitzAsync(Uri endpoint, TimeSpan timeout, CancellationToken ct)
    {
        await using var client = new FitzClient(new ClientConfig(endpoint));
        await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(timeout), ct).ConfigureAwait(false);
    }

    internal static async ValueTask WaitForCassieAsync(string connectionString, CancellationToken ct)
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

    public async ValueTask DisposeAsync()
    {
        List<Exception> failures = [];

        if (_forwarder is not null)
            await TestCleanup.DisposeAsync(_forwarder, failures).ConfigureAwait(false);

        await TestCleanup.DisposeAsync(container, failures).ConfigureAwait(false);
        TestCleanup.ThrowIfFailed(failures);
    }
}
