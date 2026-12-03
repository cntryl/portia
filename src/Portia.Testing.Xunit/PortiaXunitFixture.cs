using global::Xunit;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing;

/// <summary>An xUnit v3 assembly fixture for isolated Cassie databases and real application hosts.</summary>
/// <remarks>Register it with <c>[assembly: AssemblyFixture(typeof(PortiaXunitFixture))]</c>.
/// Providers start on demand. Set <c>CASSIE_TEST_CONNECTION_STRING</c> to attach the shared catalog
/// to a dedicated test server with permission to create and drop databases.</remarks>
public sealed class PortiaXunitFixture : IAsyncDisposable
{
    const string CassieImage = "ghcr.io/cntryl/cassie@sha256:b1c45d2d5d24f8362281f8880f4f20756ccd66debe5117973bf5c90e0f6b8eb9";
    const string FitzImage = "ghcr.io/cntryl/fitz@sha256:1f3b54911a6d9317d4c0a2c9c66a5eccb3f550b289655d621ac7b6a0253dc549";
    readonly Lock _gate = new();
    readonly TestSuiteBudget _hosted;
    readonly TestSuiteBudget _databases = new(int.MaxValue);
    readonly SemaphoreSlim _sharedCassieGate = new(1, 1);
    readonly string? _attachedCassie;
    readonly string _fitzImage;
    readonly TimeSpan _timeout;
    ManagedTestContainer? _sharedCassie;
    CassieTestCatalog? _catalog;
    Task? _disposal;
    int _cassieStarts;
    int _fitzStarts;

    /// <summary>Creates the assembly fixture without starting any services.</summary>
    public PortiaXunitFixture() : this(Math.Clamp(Environment.ProcessorCount / 2, 2, 4), TimeSpan.FromMinutes(2))
    {
    }

    internal PortiaXunitFixture(int capacity, TimeSpan timeout, string fitzImage = FitzImage, string? attachedCassie = null)
    {
        _hosted = new TestSuiteBudget(capacity);
        _timeout = timeout;
        _fitzImage = fitzImage;
        _attachedCassie = attachedCassie ?? Environment.GetEnvironmentVariable("CASSIE_TEST_CONNECTION_STRING");
    }

    internal string InstanceId { get; } = Guid.NewGuid().ToString("N");
    internal int CassieStarts => Volatile.Read(ref _cassieStarts);
    internal int FitzStarts => Volatile.Read(ref _fitzStarts);
    internal static CancellationToken TestCancellation(CancellationToken ct) =>
        ct.CanBeCanceled ? ct : TestContext.Current.CancellationToken;

    /// <summary>Creates a fresh Cassie database and initializes the application's registered schemas.</summary>
    /// <param name="configure">Registers application services and <c>AddCassieSchema</c> callbacks on the Cassie-enabled builder.</param>
    /// <param name="writePolicy">The projection transaction policy. The default uses the server's configured policy.</param>
    /// <param name="ct">Cancels setup. Defaults to the current xUnit test token.</param>
    public async ValueTask<CassieTestDatabase> CreateDatabaseAsync(
        Action<PortiaBuilder> configure,
        CassieProjectionWritePolicy writePolicy = CassieProjectionWritePolicy.CassieDefault,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(configure);
        var cancellation = TestCancellation(ct);
        var permit = await _databases.AcquireAsync(Holder("Cassie database"), _timeout, cancellation).ConfigureAwait(false);
        using var deadline = new CancellationTokenSource(_timeout);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
        CassieDatabaseLease? database = null;
        ServiceProvider? provider = null;

        try
        {
            database = await CreateDatabaseLeaseAsync(setup.Token).ConfigureAwait(false);
            setup.Token.ThrowIfCancellationRequested();
            var services = new ServiceCollection();
            configure(services.AddPortia().AddCassie(database.ConnectionString, writePolicy: writePolicy));
            provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
            await provider.InitializeCassieSchemasAsync(setup.Token).ConfigureAwait(false);
            setup.Token.ThrowIfCancellationRequested();
            return new CassieTestDatabase(provider, provider.CreateAsyncScope(), database, permit);
        }
        catch (Exception error)
        {
            List<Exception> failures = [StartupFailure(error, "Cassie database setup", deadline, cancellation)];

            if (provider is not null)
                await TestCleanup.DisposeAsync(provider, failures).ConfigureAwait(false);

            if (database is not null)
                await TestCleanup.DisposeAsync(database, failures).ConfigureAwait(false);

            await permit.DisposeAsync().ConfigureAwait(false);
            TestCleanup.ThrowIfFailed(failures);
            throw;
        }
    }

    /// <summary>Creates an isolated environment. The default provisions only a dedicated Fitz broker.</summary>
    /// <param name="options">Provider selection for this test.</param>
    /// <param name="ct">Cancels setup. Defaults to the current xUnit test token.</param>
    public async ValueTask<PortiaTest> CreateTestAsync(PortiaTestOptions? options = null, CancellationToken ct = default)
    {
        options ??= new PortiaTestOptions();

        if (!Enum.IsDefined(options.Cassie))
            throw new ArgumentOutOfRangeException(nameof(options));


        var cancellation = TestCancellation(ct);
        var permit = await _hosted.AcquireAsync(Holder("hosted test"), _timeout, cancellation).ConfigureAwait(false);
        using var deadline = new CancellationTokenSource(_timeout);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
        ManagedTestContainer? cassie = null;
        ManagedTestContainer? fitz = null;
        CassieDatabaseLease? database = null;
        string? connectionString = null;
        Uri? endpoint = null;
        var stage = "Cassie setup";

        try
        {
            if (options.Cassie == PortiaTestCassie.Database)
            {
                database = await CreateDatabaseLeaseAsync(setup.Token).ConfigureAwait(false);
                connectionString = database.ConnectionString;
            }
            else if (options.Cassie is PortiaTestCassie.DedicatedMemory or PortiaTestCassie.DedicatedPersistent)
            {
                var password = Guid.NewGuid().ToString("N");
                cassie = ManagedTestContainer.Cassie(CassieImage, InstanceId, password,
                    options.Cassie == PortiaTestCassie.DedicatedPersistent);
                await cassie.StartAsync(restartable: true, setup.Token).ConfigureAwait(false);
                Interlocked.Increment(ref _cassieStarts);
                connectionString = cassie.CassieConnectionString(password);
                await ManagedTestContainer.WaitForCassieAsync(connectionString, setup.Token).ConfigureAwait(false);
            }

            stage = "Fitz setup";

            if (options.UseFitz)
            {
                fitz = ManagedTestContainer.Fitz(_fitzImage, InstanceId);
                await fitz.StartAsync(restartable: true, setup.Token).ConfigureAwait(false);
                Interlocked.Increment(ref _fitzStarts);
                endpoint = fitz.FitzEndpoint;
                await ManagedTestContainer.WaitForFitzAsync(endpoint, _timeout, setup.Token).ConfigureAwait(false);
            }

            setup.Token.ThrowIfCancellationRequested();
            return new PortiaTest(new ManagedTestEndpoints(connectionString, endpoint), cassie, fitz, database, permit, _timeout);
        }
        catch (Exception error)
        {
            List<Exception> failures = [StartupFailure(error, stage, deadline, cancellation)];

            if (fitz is not null)
                await TestCleanup.DisposeAsync(fitz, failures).ConfigureAwait(false);

            if (cassie is not null)
                await TestCleanup.DisposeAsync(cassie, failures).ConfigureAwait(false);

            if (database is not null)
                await TestCleanup.DisposeAsync(database, failures).ConfigureAwait(false);

            await permit.DisposeAsync().ConfigureAwait(false);
            TestCleanup.ThrowIfFailed(failures);
            throw;
        }
    }

    async ValueTask<CassieDatabaseLease> CreateDatabaseLeaseAsync(CancellationToken ct)
    {
        await _sharedCassieGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            _catalog ??= await OpenCatalogAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sharedCassieGate.Release();
        }


        return await _catalog.CreateAsync(ct).ConfigureAwait(false);
    }

    async ValueTask<CassieTestCatalog> OpenCatalogAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_attachedCassie))
        {
            await ManagedTestContainer.WaitForCassieAsync(_attachedCassie, ct).ConfigureAwait(false);
            return new CassieTestCatalog(_attachedCassie, _timeout);
        }

        var password = Guid.NewGuid().ToString("N");
        var cassie = ManagedTestContainer.Cassie(CassieImage, InstanceId, password, persistent: false);

        try
        {
            await cassie.StartAsync(restartable: false, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _cassieStarts);
            var connectionString = cassie.CassieConnectionString(password);
            await ManagedTestContainer.WaitForCassieAsync(connectionString, ct).ConfigureAwait(false);
            _sharedCassie = cassie;
            return new CassieTestCatalog(connectionString, _timeout);
        }
        catch (Exception error)
        {
            List<Exception> failures = [error];
            await TestCleanup.DisposeAsync(cassie, failures).ConfigureAwait(false);
            TestCleanup.ThrowIfFailed(failures);
            throw;
        }
    }

    static Exception StartupFailure(Exception error, string stage, CancellationTokenSource deadline, CancellationToken ct) =>
        error is OperationCanceledException && !ct.IsCancellationRequested && deadline.IsCancellationRequested
            ? new TimeoutException($"Timed out during {stage}.", error)
            : error;

    static string Holder(string kind) => $"{TestContext.Current.Test?.TestDisplayName ?? "test"} ({kind})";

    /// <summary>Waits for test environments to finish and stops the assembly's owned Cassie server.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask((_disposal ??= DisposeCoreAsync(
                Task.WhenAll(_hosted.DisposeAsync().AsTask(), _databases.DisposeAsync().AsTask()))).WaitAsync(_timeout));
        }
    }

    async Task DisposeCoreAsync(Task quiescence)
    {
        await quiescence.ConfigureAwait(false);
        List<Exception> failures = [];

        if (_catalog is not null)
            await TestCleanup.DisposeAsync(_catalog, failures).ConfigureAwait(false);

        if (_sharedCassie is not null)
            await TestCleanup.DisposeAsync(_sharedCassie, failures).ConfigureAwait(false);

        _sharedCassieGate.Dispose();
        TestCleanup.ThrowIfFailed(failures);
    }
}
