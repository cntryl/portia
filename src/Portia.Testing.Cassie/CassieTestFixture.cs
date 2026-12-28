namespace Cntryl.Portia.Testing;

/// <summary>Provisions isolated Cassie databases and dedicated test servers.</summary>
/// <remarks>Set <c>CASSIE_TEST_CONNECTION_STRING</c> to create per-test databases on an existing
/// server. The supplied account must be able to create and drop databases.</remarks>
public sealed class CassieTestFixture : IAsyncDisposable
{
    // Deliberately track latest: a Cassie regression must fail tests.
    const string CassieImage = "ghcr.io/cntryl/cassie:latest";
    readonly Lock _gate = new();
    readonly TestSuiteBudget _servers = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
    readonly TestSuiteBudget _databases = new(int.MaxValue);
    readonly SemaphoreSlim _catalogGate = new(1, 1);
    readonly string? _catalogConnectionString;
    readonly TimeSpan _timeout;
    readonly TestContainerImage _image;
    CassieTestServer? _sharedServer;
    CassieTestCatalog? _catalog;
    Task? _disposal;
    int _starts;

    /// <summary>Creates the fixture without starting a server.</summary>
    public CassieTestFixture() : this(TimeSpan.FromMinutes(2), Environment.GetEnvironmentVariable("CASSIE_TEST_CONNECTION_STRING"),
        Environment.GetEnvironmentVariable("CASSIE_TEST_IMAGE") is { Length: > 0 } image ? image : CassieImage)
    {
    }

    internal CassieTestFixture(TimeSpan timeout, string? catalogConnectionString, string image = CassieImage)
    {
        _timeout = timeout;
        _image = new TestContainerImage(image);
        _catalogConnectionString = catalogConnectionString;
    }

    internal string InstanceId { get; } = Guid.NewGuid().ToString("N");
    internal int Starts => Volatile.Read(ref _starts);

    /// <summary>Adds an empty Cassie database and its <c>ConnectionStrings:Cassie</c> setting to a test.</summary>
    /// <remarks>The application host initializes its own schemas. The disposable database uses unpooled connections.</remarks>
    public async ValueTask AddDatabaseAsync(TestResources resources, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resources);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        var database = await AddDatabaseLeaseAsync(resources, deadline.Token).ConfigureAwait(false);
        deadline.Token.ThrowIfCancellationRequested();
        resources.AddSetting("ConnectionStrings:Cassie", database.ConnectionString);
    }

    /// <summary>Adds a restartable Cassie server and its <c>ConnectionStrings:Cassie</c> setting to a test.</summary>
    /// <param name="resources">The resources owned by the test.</param>
    /// <param name="persistent">Whether the server keeps its data across restarts.</param>
    /// <param name="ct">Cancels setup.</param>
    public async ValueTask AddServerAsync(TestResources resources, bool persistent = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resources);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        resources.Own(await _servers.AcquireAsync("Cassie server", _timeout, deadline.Token).ConfigureAwait(false));
        var server = resources.Own(new CassieTestServer(_image, InstanceId, persistent, _timeout));
        await StartServerAsync(server, restartable: true, deadline.Token).ConfigureAwait(false);
        deadline.Token.ThrowIfCancellationRequested();
        resources.AddSetting("ConnectionStrings:Cassie", server.ConnectionString);
    }

    /// <summary>Creates a fresh Cassie database, composes the application, and initializes its registered schemas.</summary>
    /// <remarks>The disposable database uses unpooled connections.</remarks>
    /// <param name="configure">Registers application services and <c>AddCassieSchema</c> callbacks.</param>
    /// <param name="writePolicy">The projection transaction policy. The default uses the server's configured policy.</param>
    /// <param name="ct">Cancels setup.</param>
    public async ValueTask<CassieTestDatabase> CreateDatabaseAsync(
        Action<PortiaBuilder> configure,
        CassieProjectionWritePolicy writePolicy = CassieProjectionWritePolicy.CassieDefault,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(configure);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        var resources = new TestResources();
        ApplicationFixture? application = null;

        try
        {
            var database = await AddDatabaseLeaseAsync(resources, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            application = new ApplicationFixture(
                builder => configure(builder.AddCassie(database.ConnectionString, writePolicy: writePolicy)),
                resources);
            await application.Services.InitializeCassieSchemasAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return new CassieTestDatabase(application, database.ConnectionString);
        }
        catch (Exception error)
        {
            List<Exception> failures = [error is OperationCanceledException && !ct.IsCancellationRequested && deadline.IsCancellationRequested
                ? new TimeoutException("Timed out setting up the Cassie test database.", error)
                : error];
            await TestCleanup.DisposeAsync(application is null ? resources : application, failures).ConfigureAwait(false);
            TestCleanup.ThrowIfFailed(failures);
            throw;
        }
    }

    async ValueTask<CassieDatabaseLease> AddDatabaseLeaseAsync(TestResources resources, CancellationToken ct)
    {
        resources.Own(await _databases.AcquireAsync("Cassie database", _timeout, ct).ConfigureAwait(false));
        await _catalogGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            _catalog ??= await OpenCatalogAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _catalogGate.Release();
        }

        return resources.Own(await _catalog.CreateAsync(ct).ConfigureAwait(false));
    }

    async ValueTask<CassieTestCatalog> OpenCatalogAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_catalogConnectionString))
        {
            await CassieTestServer.WaitForReadyAsync(_catalogConnectionString, ct).ConfigureAwait(false);
            return new CassieTestCatalog(_catalogConnectionString, _timeout);
        }

        var server = new CassieTestServer(_image, InstanceId, persistent: false, _timeout);

        try
        {
            await StartServerAsync(server, restartable: false, ct).ConfigureAwait(false);
            _sharedServer = server;
            return new CassieTestCatalog(server.ConnectionString, _timeout);
        }
        catch (Exception error)
        {
            List<Exception> failures = [error];
            await TestCleanup.DisposeAsync(server, failures).ConfigureAwait(false);
            TestCleanup.ThrowIfFailed(failures);
            throw;
        }
    }

    async ValueTask StartServerAsync(CassieTestServer server, bool restartable, CancellationToken ct)
    {
        await server.StartAsync(restartable, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _starts);
        await CassieTestServer.WaitForReadyAsync(server.ConnectionString, ct).ConfigureAwait(false);
    }

    /// <summary>Waits for test owners to release their databases and servers, then stops the fixture-owned catalog.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask((_disposal ??= DisposeCoreAsync(
                Task.WhenAll(_servers.DisposeAsync().AsTask(), _databases.DisposeAsync().AsTask()))).WaitAsync(_timeout));
        }
    }

    async Task DisposeCoreAsync(Task quiescence)
    {
        await quiescence.ConfigureAwait(false);
        List<Exception> failures = [];

        if (_catalog is not null)
            await TestCleanup.DisposeAsync(_catalog, failures).ConfigureAwait(false);

        if (_sharedServer is not null)
            await TestCleanup.DisposeAsync(_sharedServer, failures).ConfigureAwait(false);

        _catalogGate.Dispose();
        _image.Dispose();
        TestCleanup.ThrowIfFailed(failures);
    }
}
