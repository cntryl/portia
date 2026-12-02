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

    ManagedServicePair(IContainer cassie, IContainer fitz, ManagedTestEndpoints endpoints)
    {
        _cassie = cassie;
        _fitz = fitz;
        Endpoints = endpoints;
    }

    internal ManagedTestEndpoints Endpoints { get; private set; }

    internal static async ValueTask<ManagedServicePair> StartAsync(
        string cassieImage,
        string fitzImage,
        string fixtureId,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        var password = Guid.NewGuid().ToString("N");
        var cassie = new ContainerBuilder(cassieImage)
            .WithLabel("cntryl.portia.fixture", fixtureId)
            .WithPortBinding(5432, true)
            .WithEnvironment("CASSIE_STORAGE_MODE", "memory")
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
            return new ManagedServicePair(cassie, fitz, new ManagedTestEndpoints(connectionString, endpoint));
        }
        catch (Exception original)
        {
            var errors = new List<Exception>();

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

    internal async ValueTask ReplaceAsync(string cassieImage, string fitzImage, string fixtureId, TimeSpan timeout, CancellationToken ct)
    {
        await DisposeAsync().ConfigureAwait(false);
        var replacement = await StartAsync(cassieImage, fitzImage, fixtureId, timeout, ct).ConfigureAwait(false);
        _cassie = replacement._cassie;
        _fitz = replacement._fitz;
        Endpoints = replacement.Endpoints;
        replacement._cassie = null;
        replacement._fitz = null;
    }

    public async ValueTask DisposeAsync()
    {
        List<Exception>? errors = null;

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

    static void BindLoopback(CreateContainerParameters parameters, string port)
    {
        parameters.HostConfig ??= new HostConfig();
        parameters.HostConfig.PortBindings ??= new Dictionary<string, IList<PortBinding>>(StringComparer.Ordinal);
        parameters.HostConfig.PortBindings[port] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "" }];
    }

    static async ValueTask WaitForCassieAsync(string connectionString, CancellationToken ct)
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
