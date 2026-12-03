using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Cntryl.Portia.Testing.Xunit;

sealed class ManagedServicePair : IAsyncDisposable
{
    IContainer? _cassie;
    IContainer? _fitz;
    TestPortForwarder? _cassieForwarder;
    TestPortForwarder? _fitzForwarder;
    readonly TimeSpan _timeout;

    ManagedServicePair(
        IContainer cassie,
        IContainer fitz,
        TestPortForwarder cassieForwarder,
        TestPortForwarder fitzForwarder,
        ManagedTestEndpoints endpoints,
        TimeSpan timeout
    )
    {
        _cassie = cassie;
        _fitz = fitz;
        _cassieForwarder = cassieForwarder;
        _fitzForwarder = fitzForwarder;
        Endpoints = endpoints;
        _timeout = timeout;
    }

    internal ManagedTestEndpoints Endpoints { get; private set; }

    internal static async ValueTask<ManagedServicePair> StartAsync(
        string cassieImage,
        string fitzImage,
        string fixtureId,
        bool persistentCassie,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        var password = Guid.NewGuid().ToString("N");
        var cassie = new ContainerBuilder(cassieImage)
            .WithLabel("cntryl.portia.fixture", fixtureId)
            .WithPortBinding(5432, true)
            .WithEnvironment("CASSIE_STORAGE_MODE", persistentCassie ? "local" : "memory")
            .WithEnvironment("CASSIE_STORAGE_PATH", "/data/cassie")
            .WithEnvironment("CASSIE_ROOT_PASSWORD", password)
            .WithEnvironment("CASSIE_ALLOW_INSECURE_NON_LOOPBACK_LISTEN", "1")
            .WithCreateParameterModifier(parameters => BindLoopback(parameters, "5432/tcp"))
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(5432))
            .Build();
        var fitz = new ContainerBuilder(fitzImage)
            .WithLabel("cntryl.portia.fixture", fixtureId)
            .WithPortBinding(4090, true)
            .WithEnvironment("FITZ_ADMIN_AUTH_MODE", "open")
            .WithEnvironment("FITZ_AUTH_REQUIRED", "false")
            .WithEnvironment("FITZ_HTTP_PORT", "4090")
            .WithEnvironment("FITZ_STORAGE_MODE", "local")
            .WithEnvironment("FITZ_STORAGE_PATH", "/tmp/fitz")
            .WithEnvironment("FITZ_TCP_ENABLED", "false")
            .WithCreateParameterModifier(parameters => BindLoopback(parameters, "4090/tcp"))
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(4090))
            .Build();
        using var deadline = new CancellationTokenSource(timeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var stage = "Cassie container";
        TestPortForwarder? cassieForwarder = null;
        TestPortForwarder? fitzForwarder = null;

        try
        {
            await cassie.StartAsync(cancellation.Token).ConfigureAwait(false);
            stage = "Cassie protocol readiness";
            var connectionString = $"Host={cassie.Hostname};Port={cassie.GetMappedPublicPort(5432)};" +
                                   $"Username=root;Password={password};Database=postgres;SSL Mode=Disable";
            await WaitForCassieAsync(connectionString, cancellation.Token).ConfigureAwait(false);
            stage = "Fitz container";
            await fitz.StartAsync(cancellation.Token).ConfigureAwait(false);
            stage = "Fitz protocol readiness";
            var endpoint = new Uri($"ws://{fitz.Hostname}:{fitz.GetMappedPublicPort(4090)}/ws");
            await using var client = new FitzClient(new ClientConfig(endpoint));
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(timeout), cancellation.Token).ConfigureAwait(false);
            cassieForwarder = new TestPortForwarder(cassie.GetMappedPublicPort(5432));
            fitzForwarder = new TestPortForwarder(fitz.GetMappedPublicPort(4090));
            var stableConnection = $"Host=127.0.0.1;Port={cassieForwarder.Port};" +
                                   $"Username=root;Password={password};Database=postgres;SSL Mode=Disable";
            var stableEndpoint = new Uri($"ws://127.0.0.1:{fitzForwarder.Port}/ws");
            return new ManagedServicePair(cassie, fitz, cassieForwarder, fitzForwarder,
                new ManagedTestEndpoints(stableConnection, stableEndpoint), timeout);
        }
        catch (Exception original)
        {
            var errors = new List<Exception>();

            if (fitzForwarder is not null)
            {
                try
                {
                    await fitzForwarder.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanup)
                {
                    errors.Add(cleanup);
                }
            }

            if (cassieForwarder is not null)
            {
                try
                {
                    await cassieForwarder.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanup)
                {
                    errors.Add(cleanup);
                }
            }

            try
            {
                await fitz.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                errors.Add(cleanup);
            }

            try
            {
                await cassie.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                errors.Add(cleanup);
            }

            if (errors.Count > 0)
                original.Data["Portia.CleanupException"] = new AggregateException(errors);

            if (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
                throw new TimeoutException($"Managed service startup timed out at '{stage}'.", original);

            throw;
        }
    }

    internal async ValueTask ReplaceAsync(
        string cassieImage,
        string fitzImage,
        string fixtureId,
        bool persistentCassie,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        await DisposeAsync().ConfigureAwait(false);
        var replacement = await StartAsync(cassieImage, fitzImage, fixtureId, persistentCassie, timeout, ct).ConfigureAwait(false);
        _cassie = replacement._cassie;
        _fitz = replacement._fitz;
        _cassieForwarder = replacement._cassieForwarder;
        _fitzForwarder = replacement._fitzForwarder;
        Endpoints = replacement.Endpoints;
        replacement._cassie = null;
        replacement._fitz = null;
        replacement._cassieForwarder = null;
        replacement._fitzForwarder = null;
    }

    internal async ValueTask RestartAsync(string service, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(_timeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        try
        {
            if (service == ManagedTestEndpoints.Cassie)
            {
                var cassie = _cassie ?? throw new ObjectDisposedException(nameof(ManagedServicePair));
                var forwarder = _cassieForwarder ?? throw new ObjectDisposedException(nameof(ManagedServicePair));
                await cassie.StopAsync(cancellation.Token).ConfigureAwait(false);
                await cassie.StartAsync(cancellation.Token).ConfigureAwait(false);
                forwarder.Retarget(cassie.GetMappedPublicPort(5432));
                await WaitForCassieAsync(Endpoints.CassieConnectionString, cancellation.Token).ConfigureAwait(false);
                return;
            }

            if (service == ManagedTestEndpoints.Fitz)
            {
                var fitz = _fitz ?? throw new ObjectDisposedException(nameof(ManagedServicePair));
                var forwarder = _fitzForwarder ?? throw new ObjectDisposedException(nameof(ManagedServicePair));
                await fitz.StopAsync(cancellation.Token).ConfigureAwait(false);
                await fitz.StartAsync(cancellation.Token).ConfigureAwait(false);
                forwarder.Retarget(fitz.GetMappedPublicPort(4090));
                await using var client = new FitzClient(new ClientConfig(Endpoints.FitzEndpoint));
                await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(_timeout), cancellation.Token).ConfigureAwait(false);
                return;
            }

            throw new ArgumentException("Choose the managed Cassie or Fitz service.", nameof(service));
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out restarting managed service '{service}'.", error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Exception>? errors = null;

        if (_fitzForwarder is not null)
        {
            try
            {
                await _fitzForwarder.DisposeAsync().ConfigureAwait(false);
                _fitzForwarder = null;
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }

        if (_cassieForwarder is not null)
        {
            try
            {
                await _cassieForwarder.DisposeAsync().ConfigureAwait(false);
                _cassieForwarder = null;
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }

        if (_fitz is not null)
        {
            try
            {
                await _fitz.DisposeAsync().ConfigureAwait(false);
                _fitz = null;
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }

        if (_cassie is not null)
        {
            try
            {
                await _cassie.DisposeAsync().ConfigureAwait(false);
                _cassie = null;
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }

        if (errors is not null)
            throw new AggregateException("Could not destroy all managed test services.", errors);
    }

    internal static void BindLoopback(CreateContainerParameters parameters, string port)
    {
        parameters.HostConfig ??= new HostConfig();
        parameters.HostConfig.PortBindings ??= new Dictionary<string, IList<PortBinding>>(StringComparer.Ordinal);
        parameters.HostConfig.PortBindings[port] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "" }];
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
}
