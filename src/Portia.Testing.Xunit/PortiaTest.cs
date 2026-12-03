namespace Cntryl.Portia.Testing;

/// <summary>One test's started application host and its dedicated Cassie and Fitz services.</summary>
/// <remarks>Dispose it to stop the host and destroy the services.</remarks>
public sealed class PortiaTest : IAsyncDisposable
{
    readonly PortiaTestContext _context;

    internal PortiaTest(PortiaTestContext context) => _context = context;

    /// <summary>Gets the scoped application services.</summary>
    public IServiceProvider Services => _context.Services;

    /// <summary>Gets the connection information for this test's services.</summary>
    public ManagedTestEndpoints Endpoints => _context.Endpoints!;

    /// <summary>Restarts Cassie at the same endpoint and waits until it accepts connections.</summary>
    /// <param name="ct">Cancels the restart.</param>
    /// <remarks>Active connections are interrupted. Data survives only with <see cref="PortiaXunitFixture{TProgram}.PersistentCassie" />.</remarks>
    public ValueTask RestartCassieAsync(CancellationToken ct = default) =>
        _context.Control!.RestartAsync(ManagedTestEndpoints.Cassie, ct);

    /// <summary>Restarts Fitz at the same endpoint, keeping its data, and waits until it accepts connections.</summary>
    /// <param name="ct">Cancels the restart.</param>
    public ValueTask RestartFitzAsync(CancellationToken ct = default) =>
        _context.Control!.RestartAsync(ManagedTestEndpoints.Fitz, ct);

    /// <summary>Waits until every global workload and the given tenants' workloads have processed
    /// the events committed so far.</summary>
    /// <param name="tenants">Tenants whose workloads to wait for.</param>
    /// <param name="ct">Cancels the wait.</param>
    public async ValueTask WaitForProcessorsAsync(IReadOnlyCollection<TenantId>? tenants = null, CancellationToken ct = default)
    {
        var fence = await Services.CaptureFenceAsync(tenants, ct).ConfigureAwait(false);
        await fence.WaitForAsync(ct: ct).ConfigureAwait(false);
    }

    /// <summary>Stops the host and destroys this test's services.</summary>
    public ValueTask DisposeAsync() => _context.DisposeAsync();
}
