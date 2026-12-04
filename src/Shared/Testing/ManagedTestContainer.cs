using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;

namespace Cntryl.Portia.Testing;

sealed class ManagedTestContainer(IContainer container, int port) : IAsyncDisposable
{
    TestPortForwarder? _forwarder;

    internal int EndpointPort => _forwarder?.Port ?? container.GetMappedPublicPort(port);
    internal string EndpointHost => _forwarder is null ? container.Hostname : "127.0.0.1";

    internal static ContainerBuilder Builder(string image, string fixtureId, int port) =>
        new ContainerBuilder(image)
            .WithImagePullPolicy(image.EndsWith(":latest", StringComparison.Ordinal) ? PullPolicy.Always : PullPolicy.Missing)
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
