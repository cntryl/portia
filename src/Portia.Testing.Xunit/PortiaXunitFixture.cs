using global::Xunit;

namespace Cntryl.Portia.Testing;

/// <summary>An xUnit v3 assembly fixture for isolated application hosts.</summary>
/// <remarks>Register it with <c>[assembly: AssemblyFixture(typeof(PortiaXunitFixture))]</c>.</remarks>
public sealed class PortiaXunitFixture : IAsyncDisposable
{
    readonly TestSuiteBudget _budget;
    readonly TimeSpan _timeout;

    /// <summary>Creates the assembly fixture.</summary>
    public PortiaXunitFixture() : this(Math.Clamp(Environment.ProcessorCount / 2, 2, 4), TimeSpan.FromMinutes(2))
    {
    }

    internal PortiaXunitFixture(int capacity, TimeSpan timeout)
    {
        _budget = new TestSuiteBudget(capacity);
        _timeout = timeout;
    }

    internal static CancellationToken TestCancellation(CancellationToken ct) =>
        ct.CanBeCanceled ? ct : TestContext.Current.CancellationToken;

    /// <summary>Creates an isolated environment and optionally provisions the resources its hosts need.</summary>
    /// <param name="setup">Registers resources and their shared settings before any host starts.</param>
    /// <param name="ct">Cancels setup. Defaults to the current xUnit test token.</param>
    /// <returns>A test environment owning its hosts and registered resources.</returns>
    public async ValueTask<PortiaTest> CreateTestAsync(
        Func<TestResources, CancellationToken, ValueTask>? setup = null,
        CancellationToken ct = default
    )
    {
        var cancellation = TestCancellation(ct);
        var holder = TestContext.Current.Test?.TestDisplayName ?? "hosted test";
        var permit = await _budget.AcquireAsync(holder, _timeout, cancellation).ConfigureAwait(false);
        var resources = new TestResources();
        _ = resources.Own(permit);
        using var deadline = new CancellationTokenSource(_timeout);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);

        try
        {
            if (setup is not null)
                await setup(resources, startup.Token).ConfigureAwait(false);

            startup.Token.ThrowIfCancellationRequested();
            resources.Seal();
            return new PortiaTest(resources, _timeout);
        }
        catch (Exception error)
        {
            List<Exception> failures = [error is OperationCanceledException && !cancellation.IsCancellationRequested && deadline.IsCancellationRequested
                ? new TimeoutException("Timed out during test resource setup.", error)
                : error];
            await TestCleanup.DisposeAsync(resources, failures).ConfigureAwait(false);
            TestCleanup.ThrowIfFailed(failures);
            throw;
        }
    }

    /// <summary>Waits for test environments to finish.</summary>
    public ValueTask DisposeAsync() => _budget.ShutdownAsync(_timeout);
}
