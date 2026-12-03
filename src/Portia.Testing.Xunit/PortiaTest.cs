using System.Reflection;
using global::Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia.Testing;

/// <summary>An isolated provider environment where application hosts can start and stop independently.</summary>
public sealed class PortiaTest : IAsyncDisposable
{
    readonly Lock _gate = new();
    readonly Dictionary<string, PortiaTestHost> _hosts = [];
    readonly List<Exception> _lateStartupFailures = [];
    readonly ManagedTestContainer? _cassie;
    readonly ManagedTestContainer? _fitz;
    readonly CassieDatabaseLease? _database;
    readonly IAsyncDisposable _permit;
    readonly TimeSpan _timeout;
    Task _restart = Task.CompletedTask;
    Task? _disposal;

    internal PortiaTest(
        ManagedTestEndpoints endpoints,
        ManagedTestContainer? cassie,
        ManagedTestContainer? fitz,
        CassieDatabaseLease? database,
        IAsyncDisposable permit,
        TimeSpan timeout
    )
    {
        Endpoints = endpoints;
        _cassie = cassie;
        _fitz = fitz;
        _database = database;
        _permit = permit;
        _timeout = timeout;
    }

    /// <summary>Gets the endpoints of the selected providers.</summary>
    public ManagedTestEndpoints Endpoints { get; }

    /// <summary>Starts a named host from its application's real entry point.</summary>
    /// <typeparam name="TProgram">A type in the application's executable assembly.</typeparam>
    /// <param name="name">A name unique among this test's active hosts.</param>
    /// <param name="options">Settings, content root, and service overrides for this host.</param>
    /// <param name="ct">Cancels startup. Defaults to the current xUnit test token.</param>
    public ValueTask<PortiaTestHost> StartHostAsync<TProgram>(
        string name,
        PortiaHostOptions? options = null,
        CancellationToken ct = default
    ) where TProgram : class => StartHostAsync(typeof(TProgram).Assembly, name, options, null, ct);

    internal async ValueTask<PortiaTestHost> StartHostAsync(
        Assembly assembly,
        string name,
        PortiaHostOptions? options,
        Action<IServiceCollection>? configureTransport,
        CancellationToken ct
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (assembly == Assembly.GetEntryAssembly())
            throw new InvalidOperationException("Name a type in the application assembly. The running test assembly cannot be booted as a host.");

        var cancellation = PortiaXunitFixture.TestCancellation(ct);
        cancellation.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(_timeout);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
        Dictionary<string, string> settings = new(StringComparer.OrdinalIgnoreCase)
        {
            ["environment"] = "Development",
            ["applicationName"] = assembly.GetName().Name!,
            ["urls"] = "http://127.0.0.1:0"
        };

        if (options?.Settings is { } overrides)
        {
            foreach (var setting in overrides)
                settings[setting.Key] = setting.Value;
        }

        if (options?.ContentRoot is { } contentRoot)
            settings["contentRoot"] = contentRoot;

        if (Endpoints.CassieConnectionString is { } cassie)
            settings["ConnectionStrings:Cassie"] = cassie;

        if (Endpoints.FitzEndpoint is { } fitz)
            settings["Fitz:Endpoint"] = fitz.AbsoluteUri;

        var output = TestContext.Current.TestOutputHelper;
        PortiaTestHost host;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);

            if (_hosts.ContainsKey(name))
                throw new InvalidOperationException($"Host '{name}' is already running, starting, or stopping.");

            var entryPoint = new EntryPointHost(assembly, settings.Select(static setting => $"--{setting.Key}={setting.Value}").ToArray(),
                builder =>
                {
                    _ = builder.UseDefaultServiceProvider(provider =>
                    {
                        provider.ValidateScopes = true;
                        provider.ValidateOnBuild = true;
                    });

                    if (output is not null)
                        _ = builder.ConfigureLogging(logging => logging.AddProvider(new TestOutputLoggerProvider(output)));

                    _ = builder.ConfigureServices(services =>
                    {
                        options?.ConfigureServices?.Invoke(services);
                        configureTransport?.Invoke(services);
                    });
                });
            host = new PortiaTestHost(name, entryPoint, _timeout, StopTracking, startup.Token);
            _hosts.Add(name, host);
        }

        try
        {
            await host.WaitForStartAsync().ConfigureAwait(false);
            return host;
        }
        catch (Exception error)
        {
            var cleanup = host.StopAsync();

            if (error is OperationCanceledException)
            {
                _ = ObserveLateStartupCleanupAsync(cleanup);

                if (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
                    throw new TimeoutException($"Host '{name}' did not start within {_timeout}. Its environment remains owned until the host stops.", error);
            }
            else
            {
                try
                {
                    await cleanup.WaitAsync(_timeout, CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _ = ObserveLateStartupCleanupAsync(cleanup);
                    throw new TimeoutException($"Host '{name}' failed to start and has not stopped. Its environment is still owned.", error);
                }
                catch (Exception failure)
                {
                    throw new AggregateException($"Host '{name}' failed to start and clean up.", error, failure);
                }
            }

            throw;
        }
    }

    async Task ObserveLateStartupCleanupAsync(Task cleanup)
    {
        try
        {
            await cleanup.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (_gate)
                _lateStartupFailures.Add(error);
        }
    }

    void StopTracking(PortiaTestHost host)
    {
        lock (_gate)
            _hosts.Remove(host.Name);
    }

    /// <summary>Restarts a dedicated Cassie server at its existing endpoint.</summary>
    /// <param name="ct">Cancels the restart.</param>
    public ValueTask RestartCassieAsync(CancellationToken ct = default) =>
        RestartAsync(_cassie, "Cassie", token => ManagedTestContainer.WaitForCassieAsync(Endpoints.CassieConnectionString!, token), ct);

    /// <summary>Restarts the dedicated Fitz broker at its existing endpoint and retains broker data.</summary>
    /// <param name="ct">Cancels the restart.</param>
    public ValueTask RestartFitzAsync(CancellationToken ct = default) =>
        RestartAsync(_fitz, "Fitz", token => ManagedTestContainer.WaitForFitzAsync(Endpoints.FitzEndpoint!, _timeout, token), ct);

    ValueTask RestartAsync(ManagedTestContainer? container, string name, Func<CancellationToken, ValueTask> ready, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);

            if (container is null)
                throw new InvalidOperationException($"The test has no dedicated {name} server.");

            var cancellation = PortiaXunitFixture.TestCancellation(ct);
            _restart = RestartAfterAsync(_restart, container, ready, cancellation);
            return new ValueTask(_restart.WaitAsync(_timeout, cancellation));
        }
    }

    async Task RestartAfterAsync(
        Task previous,
        ManagedTestContainer container,
        Func<CancellationToken, ValueTask> ready,
        CancellationToken ct
    )
    {
        await IgnoreFailureAsync(previous).ConfigureAwait(false);
        using var deadline = new CancellationTokenSource(_timeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        cancellation.Token.ThrowIfCancellationRequested();
        await container.RestartAsync(cancellation.Token).ConfigureAwait(false);
        await ready(cancellation.Token).ConfigureAwait(false);
    }

    static async Task IgnoreFailureAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Stops all remaining hosts before releasing the providers and hosted-test permit.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask((_disposal ??= DisposeCoreAsync([.. _hosts.Values], _restart)).WaitAsync(_timeout));
    }

    async Task DisposeCoreAsync(PortiaTestHost[] hosts, Task restart)
    {
        await Task.Yield();
        List<Exception> failures = [];
        var stops = hosts.Select(static host => host.StopAsync()).ToArray();

        foreach (var stop in stops)
        {
            try
            {
                await stop.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }
        }

        await IgnoreFailureAsync(restart).ConfigureAwait(false);

        if (_fitz is not null)
            await TestCleanup.DisposeAsync(_fitz, failures).ConfigureAwait(false);

        if (_cassie is not null)
            await TestCleanup.DisposeAsync(_cassie, failures).ConfigureAwait(false);

        if (_database is not null)
            await TestCleanup.DisposeAsync(_database, failures).ConfigureAwait(false);

        await _permit.DisposeAsync().ConfigureAwait(false);

        lock (_gate)
            failures.AddRange(_lateStartupFailures.Where(error => !failures.Contains(error)));

        TestCleanup.ThrowIfFailed(failures);
    }
}
