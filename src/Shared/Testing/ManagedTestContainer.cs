using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;

namespace Cntryl.Portia.Testing;

sealed class ManagedTestContainer(IContainer container, TestContainerImage image, int port) : IAsyncDisposable
{
    TestPortForwarder? _forwarder;

    internal int EndpointPort => _forwarder?.Port ?? container.GetMappedPublicPort(port);
    internal string EndpointHost => _forwarder is null ? container.Hostname : "127.0.0.1";

    internal static ContainerBuilder Builder(TestContainerImage image, string fixtureId, int port) =>
        new ContainerBuilder(image.Reference)
            .WithImagePullPolicy(image.IsLatest ? _ => image.Id is null : PullPolicy.Missing)
            .WithLabel("cntryl.portia.fixture", fixtureId)
            .WithPortBinding(port, true)
            .WithCreateParameterModifier(parameters =>
            {
                if (image.Id is { } id)
                    parameters.Image = id;

                parameters.HostConfig ??= new HostConfig();
                parameters.HostConfig.PortBindings ??= new Dictionary<string, IList<PortBinding>>(StringComparer.Ordinal);
                parameters.HostConfig.PortBindings[$"{port}/tcp"] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "" }];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(port));

    internal async Task StartAsync(bool restartable, CancellationToken ct)
    {
        if (!await image.TryResolveAsync(StartAndInspectAsync, ct).ConfigureAwait(false))
            await container.StartAsync(ct).ConfigureAwait(false);

        if (restartable)
            _forwarder = new TestPortForwarder(container.GetMappedPublicPort(port));
    }

    async Task<string> StartAndInspectAsync(CancellationToken ct)
    {
        // Let Testcontainers handle the pull and registry credentials. Inspect the actual
        // container so a concurrent retag cannot change which image the fixture reuses.
        await container.StartAsync(ct).ConfigureAwait(false);
        using var client = TestcontainersSettings.OS.DockerEndpointAuthConfig
            .GetDockerClientBuilder(ResourceReaper.DefaultSessionId).Build();
        var created = await client.Containers.InspectContainerAsync(container.Id, ct).ConfigureAwait(false);
        return created.Image;
    }

    readonly Lock _gate = new();
    Task _restart = Task.CompletedTask;
    Task? _disposal;

    internal ValueTask RestartAsync(Func<CancellationToken, ValueTask> ready, TimeSpan timeout, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);

            if (_forwarder is null)
                throw new InvalidOperationException("This test server was not started with a restartable endpoint.");

            _restart = RestartAfterAsync(_restart, ready, timeout, ct);
            return new ValueTask(_restart.WaitAsync(timeout, ct));
        }
    }

    async Task RestartAfterAsync(Task previous, Func<CancellationToken, ValueTask> ready, TimeSpan timeout, CancellationToken ct)
    {
        await Task.Yield();
        await IgnoreRestartFailureAsync(previous).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        await container.StopAsync(deadline.Token).ConfigureAwait(false);
        await container.StartAsync(deadline.Token).ConfigureAwait(false);
        _forwarder!.Retarget(container.GetMappedPublicPort(port));
        await ready(deadline.Token).ConfigureAwait(false);
    }

    static async Task IgnoreRestartFailureAsync(Task restart)
    {
        try
        {
            await restart.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Restart failures are reported by the caller's original wait.
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= DisposeCoreAsync(_restart));
    }

    async Task DisposeCoreAsync(Task restart)
    {
        await Task.Yield();
        await IgnoreRestartFailureAsync(restart).ConfigureAwait(false);
        List<Exception> failures = [];

        if (_forwarder is not null)
            await TestCleanup.DisposeAsync(_forwarder, failures).ConfigureAwait(false);

        await TestCleanup.DisposeAsync(container, failures).ConfigureAwait(false);
        TestCleanup.ThrowIfFailed(failures);
    }
}
