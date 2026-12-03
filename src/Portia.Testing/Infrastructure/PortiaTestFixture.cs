using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Testing;

/// <summary>Owns the host and infrastructure provisioned for one test.</summary>
/// <remarks>The factory creating an environment must clean up partial provisioning if it throws.
/// The release callback must quarantine resources if reset or destruction fails.</remarks>
public sealed class PortiaTestEnvironment
{
    readonly Func<ValueTask> _release;

    /// <summary>Transfers an unstarted host and its owned infrastructure to the fixture.</summary>
    /// <param name="host">The normally composed, unstarted application host.</param>
    /// <param name="release">Releases or destroys its test-owned infrastructure after the host stops.</param>
    /// <param name="endpoints">Named connection information for this isolated environment.</param>
    /// <param name="serviceControl">Optional controls for the test-owned services.</param>
    public PortiaTestEnvironment(
        IHost host,
        Func<ValueTask> release,
        IReadOnlyDictionary<string, string>? endpoints = null,
        ITestServiceControl? serviceControl = null
    )
    {
        Host = host ?? throw new ArgumentNullException(nameof(host));
        _release = release ?? throw new ArgumentNullException(nameof(release));
        Endpoints = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(
            endpoints ?? new Dictionary<string, string>(), StringComparer.Ordinal));
        ServiceControl = serviceControl;
    }

    internal IHost Host { get; }

    internal IReadOnlyDictionary<string, string> Endpoints { get; }

    internal ITestServiceControl? ServiceControl { get; }

    internal ValueTask ReleaseAsync() => _release();
}

/// <summary>Coordinates isolated application hosts and a suite-wide concurrency budget.</summary>
/// <remarks>The environment factory configures the application's normal host and must clean up
/// partial provisioning before throwing. Stop failures retain the resource and budget permit rather
/// than returning a resource that may still have active workers.</remarks>
public sealed class PortiaTestFixture : IAsyncDisposable
{
    readonly TestSuiteBudget _budget;
    readonly TimeSpan _timeout;
    readonly Func<CancellationToken, ValueTask<PortiaTestEnvironment>> _create;
    readonly Lock _quarantineGate = new();
    readonly List<(PortiaTestEnvironment Environment, IAsyncDisposable Permit, Exception Failure)> _quarantined = [];

    /// <summary>Creates a bounded fixture around an isolated environment factory.</summary>
    /// <param name="capacity">Maximum active tests.</param>
    /// <param name="timeout">Maximum wait for a suite permit and, separately, for environment startup.</param>
    /// <param name="create">Creates an isolated environment with an unstarted host.</param>
    public PortiaTestFixture(int capacity, TimeSpan timeout, Func<CancellationToken, ValueTask<PortiaTestEnvironment>> create)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromMilliseconds(int.MaxValue));
        _budget = new TestSuiteBudget(capacity);
        _timeout = timeout;
        _create = create ?? throw new ArgumentNullException(nameof(create));
    }

    /// <summary>Starts an isolated host and creates a test service scope.</summary>
    /// <param name="holder">A diagnostic name for the test.</param>
    /// <param name="ct">Cancels acquisition and startup.</param>
    /// <returns>An asynchronously disposable test context.</returns>
    public async ValueTask<PortiaTestContext> CreateTestAsync(string holder, CancellationToken ct = default)
    {
        var permit = await _budget.AcquireAsync(holder, _timeout, ct).ConfigureAwait(false);
        var cancellation = new CancellationTokenSource();
        var stage = new StartupStage();
        var startup = Task.Run(() => StartAsync(permit, stage, cancellation.Token), CancellationToken.None);
        var deadline = Task.Delay(_timeout, ct);

        if (await Task.WhenAny(startup, deadline).ConfigureAwait(false) == startup)
        {
            cancellation.Dispose();
            return await startup.ConfigureAwait(false);
        }

        var cancelCallbacks = cancellation.CancelAsync();
        stage.CancellationCallbacks.TrySetResult(cancelCallbacks);
        _ = FinishLateStartupAsync(startup, cancelCallbacks, cancellation);
        ct.ThrowIfCancellationRequested();
        throw new TimeoutException($"Test '{holder}' timed out during startup stage '{stage.Name}'. " +
                                   "Its environment and suite permit remain held until startup and cleanup finish.");
    }

    async Task<PortiaTestContext> StartAsync(IAsyncDisposable permit, StartupStage stage, CancellationToken ct)
    {
        PortiaTestEnvironment? environment = null;

        try
        {
            environment = await _create(ct).ConfigureAwait(false)
                          ?? throw new InvalidOperationException("The test environment factory returned null.");
            ct.ThrowIfCancellationRequested();
            stage.Name = "host startup";
            await environment.Host.StartAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            stage.Name = "service scope";
            var scope = environment.Host.Services.CreateAsyncScope();
            return new PortiaTestContext(this, environment, scope, permit);
        }
        catch (Exception original)
        {
            try
            {
                if (ct.IsCancellationRequested)
                {
                    try
                    {
                        await (await stage.CancellationCallbacks.Task.ConfigureAwait(false)).ConfigureAwait(false);
                    }
                    catch (Exception callbackFailure)
                    {
                        original.Data["Portia.CancellationException"] = callbackFailure;
                    }
                }

                if (environment is not null)
                {
                    await environment.Host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                    await DisposeHostAsync(environment.Host).ConfigureAwait(false);
                    await environment.ReleaseAsync().ConfigureAwait(false);
                }

                await permit.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                original.Data["Portia.CleanupException"] = cleanup;

                if (environment is not null)
                    Quarantine(environment, permit, cleanup);
            }

            throw;
        }
    }

    static async Task FinishLateStartupAsync(
        Task<PortiaTestContext> startup,
        Task cancelCallbacks,
        CancellationTokenSource cancellation
    )
    {
        try
        {
            try
            {
                await cancelCallbacks.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The callbacks have completed even when one reported a failure.
            }

            var context = await startup.ConfigureAwait(false);
            await context.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The startup path already quarantines failed cleanup and retains its permit.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    internal void Quarantine(PortiaTestEnvironment environment, IAsyncDisposable permit, Exception failure)
    {
        lock (_quarantineGate)
            _quarantined.Add((environment, permit, failure));
    }

    sealed class StartupStage
    {
        string _name = "environment provisioning";

        internal TaskCompletionSource<Task> CancellationCallbacks { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal string Name
        {
            get => Volatile.Read(ref _name);
            set => Volatile.Write(ref _name, value);
        }
    }

    internal static async ValueTask DisposeHostAsync(IHost host)
    {
        if (host is IAsyncDisposable asynchronous)
            await asynchronous.DisposeAsync().ConfigureAwait(false);
        else
            host.Dispose();
    }

    /// <summary>Stops new tests and waits for all test contexts to release their permits.</summary>
    public ValueTask DisposeAsync() => _budget.DisposeAsync();

    /// <summary>Stops new tests and waits for active contexts up to a diagnostic timeout.</summary>
    /// <param name="timeout">The maximum wait for outstanding contexts.</param>
    /// <param name="ct">Cancels the wait without canceling shutdown.</param>
    public ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken ct = default) => _budget.ShutdownAsync(timeout, ct);
}

/// <summary>A host service scope and its exclusive isolated test environment.</summary>
public sealed class PortiaTestContext : IAsyncDisposable
{
    readonly PortiaTestFixture _fixture;
    readonly PortiaTestEnvironment _environment;
    readonly AsyncServiceScope _scope;
    readonly IAsyncDisposable _permit;
    readonly object _gate = new();
    Task? _disposal;

    internal PortiaTestContext(PortiaTestFixture fixture, PortiaTestEnvironment environment, AsyncServiceScope scope, IAsyncDisposable permit)
    {
        _fixture = fixture;
        _environment = environment;
        _scope = scope;
        _permit = permit;
    }

    /// <summary>Gets the scoped application services for this test.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    /// <summary>Gets the named connection information for this isolated environment.</summary>
    public IReadOnlyDictionary<string, string> Endpoints => _environment.Endpoints;

    /// <summary>Gets the optional controls for the services owned by this test.</summary>
    public ITestServiceControl? ServiceControl => _environment.ServiceControl;

    /// <summary>Stops the host before releasing the environment and its concurrency permit.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    async Task DisposeCoreAsync()
    {
        await Task.Yield();

        try
        {
            await _scope.DisposeAsync().ConfigureAwait(false);
            await _environment.Host.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await PortiaTestFixture.DisposeHostAsync(_environment.Host).ConfigureAwait(false);
            await _environment.ReleaseAsync().ConfigureAwait(false);
            await _permit.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _fixture.Quarantine(_environment, _permit, failure);
            throw;
        }
    }
}
