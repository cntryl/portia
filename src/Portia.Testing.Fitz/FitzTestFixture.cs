using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia.Testing;

/// <summary>Provisions an isolated Fitz broker per test.</summary>
public sealed class FitzTestFixture : IAsyncDisposable
{
    // Deliberately track latest: a Fitz regression must fail tests.
    const string FitzImage = "ghcr.io/cntryl/fitz:latest";
    readonly TestSuiteBudget _brokers;
    readonly TimeSpan _timeout;
    readonly TestContainerImage _image;
    int _starts;

    /// <summary>Creates the fixture without starting a broker.</summary>
    public FitzTestFixture() : this(Math.Clamp(Environment.ProcessorCount / 2, 2, 4), TimeSpan.FromMinutes(2),
        Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") is { Length: > 0 } image ? image : FitzImage)
    {
    }

    internal FitzTestFixture(int capacity, TimeSpan timeout, string fitzImage = FitzImage)
    {
        _brokers = new TestSuiteBudget(capacity);
        _timeout = timeout;
        _image = new TestContainerImage(fitzImage);
    }

    internal string InstanceId { get; } = Guid.NewGuid().ToString("N");
    internal int Starts => Volatile.Read(ref _starts);

    /// <summary>Adds a restartable Fitz broker and its <c>Fitz:Endpoint</c> setting to a test.</summary>
    public async ValueTask AddBrokerAsync(TestResources resources, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resources);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        var broker = await StartBrokerAsync(resources, restartable: true, deadline.Token).ConfigureAwait(false);
        await using var client = await broker.ConnectAsync(deadline.Token).ConfigureAwait(false);
        deadline.Token.ThrowIfCancellationRequested();
        resources.AddSetting("Fitz:Endpoint", broker.Endpoint.AbsoluteUri);
    }

    /// <summary>Composes a host-free application with a connected client to an isolated Fitz broker.</summary>
    /// <param name="configure">Registers application services and features.</param>
    /// <param name="ct">Cancels setup.</param>
    public async ValueTask<ApplicationFixture> CreateApplicationAsync(Action<PortiaBuilder> configure, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(configure);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        var resources = new TestResources();
        ApplicationFixture? application = null;

        try
        {
            var broker = await StartBrokerAsync(resources, restartable: false, deadline.Token).ConfigureAwait(false);
            var client = resources.Own(await broker.ConnectAsync(deadline.Token).ConfigureAwait(false));
            deadline.Token.ThrowIfCancellationRequested();
            application = new ApplicationFixture(builder =>
            {
                configure(builder);
                builder.Services.TryAddSingleton<IFitzClientAccessor>(new FixtureClientAccessor(client));
            }, resources);
            deadline.Token.ThrowIfCancellationRequested();
            return application;
        }
        catch (Exception error)
        {
            List<Exception> failures = [error is OperationCanceledException && !ct.IsCancellationRequested && deadline.IsCancellationRequested
                ? new TimeoutException("Timed out setting up the Fitz test application.", error)
                : error];
            await TestCleanup.DisposeAsync(application is null ? resources : application, failures).ConfigureAwait(false);
            TestCleanup.ThrowIfFailed(failures);
            throw;
        }
    }

    async ValueTask<FitzTestBroker> StartBrokerAsync(TestResources resources, bool restartable, CancellationToken ct)
    {
        resources.Own(await _brokers.AcquireAsync("Fitz broker", _timeout, ct).ConfigureAwait(false));
        var broker = resources.Own(new FitzTestBroker(_image, InstanceId, _timeout));
        await broker.StartAsync(restartable, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _starts);
        return broker;
    }

    /// <summary>Stops provisioning and waits for the test owners to release their brokers.</summary>
    public async ValueTask DisposeAsync()
    {
        await _brokers.ShutdownAsync(_timeout).ConfigureAwait(false);
        _image.Dispose();
    }

    sealed class FixtureClientAccessor(IFitzClient client) : IFitzClientAccessor
    {
        public IFitzClient Client { get; } = client;
    }
}
