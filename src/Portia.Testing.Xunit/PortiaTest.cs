using System.Reflection;
using global::Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia.Testing;

/// <summary>An isolated test environment where application hosts can start and stop independently.</summary>
public sealed class PortiaTest : IAsyncDisposable
{
    readonly Lock _gate = new();
    readonly Dictionary<string, PortiaTestHost> _hosts = [];
    readonly List<Exception> _lateStartupFailures = [];
    readonly TestResources _resources;
    readonly TimeSpan _timeout;
    Task? _disposal;

    internal PortiaTest(TestResources resources, TimeSpan timeout)
    {
        _resources = resources;
        _timeout = timeout;
    }

    /// <summary>Polls a read-only observation until the application returns the expected outcome.</summary>
    /// <typeparam name="T">The type returned by the observation.</typeparam>
    /// <param name="description">A description of the expected outcome for timeout diagnostics.</param>
    /// <param name="observe">Reads the current state and honors the wait's cancellation token.</param>
    /// <param name="isComplete">Returns true when the observation satisfies the test.</param>
    /// <param name="timeout">The wait deadline. Defaults to 30 seconds.</param>
    /// <param name="ct">Cancels the wait. Defaults to the current xUnit test token.</param>
    /// <returns>The first observation that satisfies the completion predicate.</returns>
    public static async ValueTask<T> WaitForOutcomeAsync<T>(
        string description,
        Func<CancellationToken, ValueTask<T>> observe,
        Func<T, bool> isComplete,
        TimeSpan? timeout = null,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(observe);
        ArgumentNullException.ThrowIfNull(isComplete);
        var duration = timeout ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero, nameof(timeout));

        var caller = PortiaXunitFixture.TestCancellation(ct);
        using var deadline = new CancellationTokenSource(duration);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(caller, deadline.Token);
        var observed = false;
        T? last = default;

        try
        {
            while (true)
            {
                wait.Token.ThrowIfCancellationRequested();
                last = await observe(wait.Token).AsTask().WaitAsync(wait.Token).ConfigureAwait(false);
                observed = true;
                wait.Token.ThrowIfCancellationRequested();

                if (isComplete(last))
                    return last;

                await Task.Delay(TimeSpan.FromMilliseconds(50), wait.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException error) when (error.CancellationToken == wait.Token)
        {
            caller.ThrowIfCancellationRequested();

            if (deadline.IsCancellationRequested)
            {
                var observation = observed ? last?.ToString() ?? "<null>" : "<none>";
                throw new TimeoutException(
                    $"Timed out after {duration} waiting for {description}. Last observation: {observation}.", error);
            }

            throw;
        }
    }

    /// <summary>Gets the default settings contributed by the test's resources.</summary>
    public IReadOnlyDictionary<string, string> Settings => _resources.Settings;

    /// <summary>Gets the single owned resource of the requested type.</summary>
    public T GetResource<T>() where T : class, IAsyncDisposable => _resources.Get<T>();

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

        foreach (var setting in _resources.Settings)
            settings[setting.Key] = setting.Value;

        if (options?.Settings is { } overrides)
        {
            foreach (var setting in overrides)
                settings[setting.Key] = setting.Value;
        }

        if (options?.ContentRoot is { } contentRoot)
            settings["contentRoot"] = contentRoot;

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

    /// <summary>Stops all remaining hosts before releasing the resources owned by the test.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask((_disposal ??= DisposeCoreAsync([.. _hosts.Values])).WaitAsync(_timeout));
    }

    async Task DisposeCoreAsync(PortiaTestHost[] hosts)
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

        await TestCleanup.DisposeAsync(_resources, failures).ConfigureAwait(false);

        lock (_gate)
            failures.AddRange(_lateStartupFailures.Where(error => !failures.Contains(error)));

        TestCleanup.ThrowIfFailed(failures);
    }
}
