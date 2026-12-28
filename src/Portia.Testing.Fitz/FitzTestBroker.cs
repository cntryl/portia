using Cntryl.Fitz;

namespace Cntryl.Portia.Testing;

/// <summary>An isolated Fitz broker owned by a test.</summary>
public sealed class FitzTestBroker : IAsyncDisposable
{
    const int Port = 4090;
    readonly ManagedTestContainer _container;
    readonly TimeSpan _timeout;

    internal FitzTestBroker(TestContainerImage image, string fixtureId, TimeSpan timeout)
    {
        _timeout = timeout;
        _container = new ManagedTestContainer(ManagedTestContainer.Builder(image, fixtureId, Port)
            .WithEnvironment("OTEL_ENABLED", "false")
            .WithEnvironment("FITZ_ADMIN_AUTH_MODE", "open")
            .WithEnvironment("FITZ_AUTH_REQUIRED", "false")
            .WithEnvironment("FITZ_HTTP_PORT", "4090")
            // Leave time for Fitz to release its storage lease before Docker's stop deadline.
            .WithEnvironment("FITZ_DRAIN_GRACE_SECONDS", "1")
            .WithEnvironment("FITZ_STORAGE_MODE", "local")
            .WithEnvironment("FITZ_STORAGE_PATH", "/tmp/fitz")
            .WithEnvironment("FITZ_TCP_ENABLED", "false")
            .Build(), image, Port);
    }

    /// <summary>Gets the broker's WebSocket endpoint.</summary>
    public Uri Endpoint => new UriBuilder("ws", _container.EndpointHost, _container.EndpointPort, "ws").Uri;

    internal Task StartAsync(bool restartable, CancellationToken ct) => _container.StartAsync(restartable, ct);

    internal async ValueTask<FitzClient> ConnectAsync(CancellationToken ct)
    {
        var client = new FitzClient(new ClientConfig(Endpoint));

        try
        {
            var readiness = new ConnectWhenReadyOptions(_timeout,
                Backoff: TimeSpan.FromMilliseconds(50), MaxBackoff: TimeSpan.FromMilliseconds(100));
            await client.ConnectWhenReadyAsync(readiness, ct).ConfigureAwait(false);
            return client;
        }
        catch (Exception error)
        {
            List<Exception> failures = [error];
            await TestCleanup.DisposeAsync(client, failures).ConfigureAwait(false);
            TestCleanup.ThrowIfFailed(failures);
            throw;
        }
    }

    async ValueTask WaitForReadyAsync(CancellationToken ct)
    {
        await using var client = await ConnectAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Restarts the broker and waits for it to accept connections at the same endpoint.</summary>
    public ValueTask RestartAsync(CancellationToken ct = default) => _container.RestartAsync(WaitForReadyAsync, _timeout, ct);

    /// <summary>Stops the broker and removes its container.</summary>
    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
