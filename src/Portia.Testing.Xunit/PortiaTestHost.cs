using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Testing;

/// <summary>A named application host and its test service scope.</summary>
public sealed class PortiaTestHost : IAsyncDisposable
{
    readonly Lock _gate = new();
    readonly CancellationTokenSource _shutdown = new();
    readonly EntryPointHost _entryPoint;
    readonly Task<AsyncServiceScope> _starting;
    readonly TimeSpan _timeout;
    readonly Action<PortiaTestHost> _onStopped;
    IHost? _host;
    Task? _disposal;

    internal PortiaTestHost(
        string name,
        EntryPointHost entryPoint,
        TimeSpan timeout,
        Action<PortiaTestHost> onStopped,
        CancellationToken ct
    )
    {
        Name = name;
        _entryPoint = entryPoint;
        _timeout = timeout;
        _onStopped = onStopped;
        // Establish the linked token before the handle is exposed to environment disposal.
        var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        _starting = StartAsync(startup);
    }

    /// <summary>Gets the host's name in its test environment.</summary>
    public string Name { get; }

    /// <summary>Gets the host's scoped application services.</summary>
    public IServiceProvider Services => _starting.GetAwaiter().GetResult().ServiceProvider;

    async Task<AsyncServiceScope> StartAsync(CancellationTokenSource startup)
    {
        using (startup)
        {
            _host = await _entryPoint.WaitForStartAsync(startup.Token).ConfigureAwait(false);
            startup.Token.ThrowIfCancellationRequested();
            return _host.Services.CreateAsyncScope();
        }
    }

    internal Task WaitForStartAsync() => _starting;

    /// <summary>Waits for this host's named workload to commit through the source position captured now.</summary>
    /// <param name="identity">The registered workload name and its tenant for per-tenant workloads.</param>
    /// <param name="timeout">The combined capture and wait limit. Defaults to 30 seconds.</param>
    /// <param name="ct">Cancels capture or wait. Defaults to the current xUnit test token.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026", Justification = "One overload selects by component type and tenant, the other by workload identity.")]
    public ValueTask WaitForProcessorAsync(WorkloadIdentity identity, TimeSpan? timeout = null, CancellationToken ct = default) =>
        TestProcessorFence.WaitForWorkloadAsync(_host!.Services, identity, timeout, PortiaXunitFixture.TestCancellation(ct));

    /// <summary>Waits for the registered processor to handle the events committed before this call.</summary>
    /// <typeparam name="T">The application projector or reactor.</typeparam>
    /// <param name="tenant">The tenant for a per-tenant processor. Omit it for a global processor.</param>
    /// <param name="timeout">The combined capture and wait limit. Defaults to 30 seconds.</param>
    /// <param name="ct">Cancels capture or wait. Defaults to the current xUnit test token.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026", Justification = "One overload selects by component type and tenant, the other by workload identity.")]
    public ValueTask WaitForProcessorAsync<T>(TenantId? tenant = null, TimeSpan? timeout = null, CancellationToken ct = default)
        where T : class
    {
        var registration = Services.GetServices<WorkloadRegistration>()
            .SingleOrDefault(candidate => candidate.ComponentType == typeof(T))
            ?? throw new InvalidOperationException($"Processor '{typeof(T).Name}' is not registered on this host.");
        return WaitForProcessorAsync(new WorkloadIdentity(registration.Name, tenant), timeout, ct);
    }

    /// <summary>Stops just this host. Its environment and other hosts remain available.</summary>
    /// <remarks>If the stop times out, the environment retains its providers while shutdown continues.</remarks>
    public ValueTask DisposeAsync() => new(StopAsync().WaitAsync(_timeout));

    internal Task StopAsync()
    {
        _entryPoint.AbandonStartup();
        lock (_gate)
            return _disposal ??= StopCoreAsync();
    }

    async Task StopCoreAsync()
    {
        await Task.Yield();
        List<Exception> failures = [];

        try
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        AsyncServiceScope? scope = null;

        try
        {
            scope = await _starting.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // StartHostAsync reports startup failures. There is no test scope to dispose.
        }

        try
        {
            await _entryPoint.StopAsync(scope).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }
        finally
        {
            _shutdown.Dispose();
            _onStopped(this);
        }

        TestCleanup.ThrowIfFailed(failures);
    }
}
