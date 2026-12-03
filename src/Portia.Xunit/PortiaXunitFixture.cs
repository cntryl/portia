using global::Xunit;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Testing.Xunit;

/// <summary>Connection information for one isolated pair of managed services.</summary>
public sealed class ManagedTestEndpoints
{
    internal ManagedTestEndpoints(string cassieConnectionString, Uri fitzEndpoint)
    {
        CassieConnectionString = cassieConnectionString;
        FitzEndpoint = fitzEndpoint;
    }

    internal const string Cassie = "cassie";
    internal const string Fitz = "fitz";

    /// <summary>Gets the Cassie connection string.</summary>
    public string CassieConnectionString { get; }

    /// <summary>Gets the Fitz WebSocket endpoint.</summary>
    public Uri FitzEndpoint { get; }
}

/// <summary>An xUnit v3 assembly fixture that prestarts isolated Cassie and Fitz service pairs.</summary>
/// <remarks>Derive from this class and configure the application's normal host in
/// <see cref="ConfigureHost" />. Each returned test has a whole Cassie server and whole Fitz broker.
/// Services are destroyed and replaced after use; no application state reset is inferred.</remarks>
public abstract class PortiaXunitFixture : IAsyncLifetime
{
    TestResourcePool<ManagedServicePair>? _pool;
    PortiaTestFixture? _fixture;
    TimeSpan _shutdownTimeout;

    internal string InstanceId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Gets the number of tests that can run at once, each with its own Cassie and Fitz pair.</summary>
    /// <remarks>Defaults to half the processor count, between 1 and 4.</remarks>
    protected virtual int Capacity => Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>Gets whether Cassie retains its local storage across a controlled restart.</summary>
    protected virtual bool PersistentCassie => false;

    /// <summary>Gets the startup and shutdown timeout.</summary>
    protected virtual TimeSpan Timeout => TimeSpan.FromMinutes(2);

    /// <summary>Gets the immutable Cassie image reference.</summary>
    protected virtual string CassieImage =>
        "ghcr.io/cntryl/cassie@sha256:b1c45d2d5d24f8362281f8880f4f20756ccd66debe5117973bf5c90e0f6b8eb9";

    /// <summary>Gets the immutable Fitz image reference.</summary>
    protected virtual string FitzImage =>
        "ghcr.io/cntryl/fitz@sha256:1f3b54911a6d9317d4c0a2c9c66a5eccb3f550b289655d621ac7b6a0253dc549";

    /// <summary>Configures the application's normal host for the supplied isolated endpoints.</summary>
    /// <param name="builder">The host builder; the fixture enables service-provider validation after configuration.</param>
    /// <param name="endpoints">The test's dedicated services.</param>
    protected abstract void ConfigureHost(IHostBuilder builder, ManagedTestEndpoints endpoints);

    /// <summary>Prestarts all dedicated service pairs before tests begin.</summary>
    public async ValueTask InitializeAsync()
    {
        if (_pool is not null || _fixture is not null)
            throw new InvalidOperationException("The fixture is already initialized.");

        var capacity = Capacity;
        var timeout = Timeout;
        var cassieImage = CassieImage;
        var fitzImage = FitzImage;
        var persistentCassie = PersistentCassie;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromMilliseconds(int.MaxValue));
        ArgumentException.ThrowIfNullOrWhiteSpace(cassieImage);
        ArgumentException.ThrowIfNullOrWhiteSpace(fitzImage);
        var starting = Enumerable.Range(0, capacity)
            .Select(_ => ManagedServicePair.StartAsync(cassieImage, fitzImage, InstanceId, persistentCassie, timeout,
                TestContext.Current.CancellationToken).AsTask())
            .ToArray();
        var pairs = new List<ManagedServicePair>();

        try
        {
            try
            {
                await Task.WhenAll(starting).ConfigureAwait(false);
            }
            finally
            {
                // WhenAll has observed every start, so successful pairs are owned here even when another failed.
                pairs.AddRange(starting.Where(static task => task.IsCompletedSuccessfully).Select(static task => task.Result));
            }

            _pool = new TestResourcePool<ManagedServicePair>(pairs,
                (pair, ct) => pair.ReplaceAsync(cassieImage, fitzImage, InstanceId, persistentCassie, timeout, ct),
                static pair => pair.DisposeAsync());
            _fixture = new PortiaTestFixture(capacity, timeout, CreateEnvironmentAsync);
            _shutdownTimeout = timeout;
        }
        catch (Exception original)
        {
            var errors = new List<Exception> { original };

            foreach (var pair in pairs)
            {
                try
                {
                    await pair.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanup)
                {
                    errors.Add(cleanup);
                }
            }

            if (errors.Count > 1)
                throw new AggregateException("Managed fixture initialization and cleanup failed.", errors);

            throw;
        }
    }

    /// <summary>Starts the application host on a dedicated Cassie and Fitz pair for the current test.</summary>
    /// <param name="ct">Cancels acquisition and startup; defaults to the current xUnit test's token.</param>
    /// <returns>The started test; dispose it when the test ends.</returns>
    public async ValueTask<PortiaTest> CreateTestAsync(CancellationToken ct = default)
    {
        var fixture = _fixture ?? throw new InvalidOperationException("Initialize the fixture before creating a test.");
        var holder = TestContext.Current.Test?.TestDisplayName ?? "test";
        var cancellation = ct.CanBeCanceled ? ct : TestContext.Current.CancellationToken;
        return new PortiaTest(await fixture.CreateTestAsync(holder, cancellation).ConfigureAwait(false));
    }

    async ValueTask<PortiaTestEnvironment> CreateEnvironmentAsync(CancellationToken ct)
    {
        var lease = await (_pool ?? throw new InvalidOperationException("The fixture is not initialized."))
            .RentAsync(ct).ConfigureAwait(false);

        try
        {
            var endpoints = lease.Resource.Endpoints;
            var builder = new HostBuilder();
            ConfigureHost(builder, endpoints);
            _ = builder.UseDefaultServiceProvider(options =>
            {
                options.ValidateScopes = true;
                options.ValidateOnBuild = true;
            });
            var host = builder.Build();
            var control = new ManagedServiceLeaseControl(lease, _shutdownTimeout);
            return new PortiaTestEnvironment(host, control.ReleaseAsync, endpoints, control);
        }
        catch (Exception original)
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                original.Data["Portia.CleanupException"] = cleanup;
            }

            throw;
        }
    }

    /// <summary>Stops active tests and destroys the owned service pairs.</summary>
    /// <remarks>A test that does not stop within the timeout keeps its own service pair; every idle
    /// pair is still destroyed, and the shutdown failure names the holder.</remarks>
    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        Exception? shutdownFailure = null;

        try
        {
            if (_fixture is not null)
                await _fixture.ShutdownAsync(_shutdownTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            shutdownFailure = ex;
        }

        try
        {
            if (_pool is not null)
                await _pool.DisposeAsync().AsTask().WaitAsync(_shutdownTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException) when (shutdownFailure is not null)
        {
            // The stuck holder reported by the shutdown failure still owns its pair.
        }
        catch (Exception ex) when (shutdownFailure is not null)
        {
            throw new AggregateException("Managed fixture shutdown and service disposal failed.", shutdownFailure, ex);
        }

        if (shutdownFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(shutdownFailure);
    }
}
