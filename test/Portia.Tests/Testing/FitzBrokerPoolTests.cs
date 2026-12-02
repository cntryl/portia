using Cntryl.Portia.Fitz.Testing;

namespace Cntryl.Portia;

/// <summary>Exercises test-owned broker isolation without requiring a process runner.</summary>
public sealed class FitzBrokerPoolTests
{
    /// <summary>The broker stop error does not replace the client failure that caused quarantine.</summary>
    [Fact]
    public async Task ShouldPreserveClientFailureGivenBrokerStopFailure()
    {
        // Arrange
        var clientFailure = new IOException("client shutdown failed");
        var stopFailure = new IOException("broker shutdown failed");
        await using var pool = new FitzBrokerPool(1, _ => ValueTask.FromResult(new FitzTestBroker(
            new ClientConfig(new Uri("ws://127.0.0.1:4001/ws")), () => ValueTask.FromException(stopFailure))));
        var lease = await pool.RentAsync(TestContext.Current.CancellationToken);
        lease.Quarantine(clientFailure);

        // Act
        var failure = await Record.ExceptionAsync(() => lease.DisposeAsync().AsTask());

        // Assert
        Assert.Same(clientFailure, failure);
        Assert.Same(stopFailure, clientFailure.Data["Portia.CleanupException"]);
    }

    /// <summary>A broker returned by a factory after cancellation is destroyed instead of leased.</summary>
    [Fact]
    public async Task ShouldDestroyBrokerGivenCancellationDuringStartup()
    {
        // Arrange
        using var canceled = new CancellationTokenSource();
        var stopped = 0;
        await using var pool = new FitzBrokerPool(1, _ =>
        {
            canceled.Cancel();
            return ValueTask.FromResult(new FitzTestBroker(new ClientConfig(new Uri("ws://127.0.0.1:4001/ws")),
                () => { stopped++; return ValueTask.CompletedTask; }));
        });

        // Act
        var failure = await Record.ExceptionAsync(() => pool.RentAsync(canceled.Token).AsTask());

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(1, stopped);
    }

    /// <summary>A broker whose client could not be closed is destroyed and the pool is quarantined.</summary>
    [Fact]
    public async Task ShouldQuarantinePoolGivenUnclosedClient()
    {
        // Arrange
        var failure = new IOException("client shutdown failed");
        var stopped = 0;
        await using var pool = new FitzBrokerPool(1, _ => ValueTask.FromResult(new FitzTestBroker(
            new ClientConfig(new Uri("ws://127.0.0.1:4001/ws")),
            () => { stopped++; return ValueTask.CompletedTask; })));
        var lease = await pool.RentAsync(TestContext.Current.CancellationToken);
        lease.Quarantine(failure);

        // Act
        var actual = await Record.ExceptionAsync(() => lease.DisposeAsync().AsTask());
        var rentFailure = await Record.ExceptionAsync(() => pool.RentAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Same(failure, actual);
        Assert.Equal(1, stopped);
        Assert.Same(failure, Assert.IsType<InvalidOperationException>(rentFailure).InnerException);
    }

    /// <summary>A returned broker is destroyed and the next lease gets a fresh broker.</summary>
    [Fact]
    public async Task ShouldReplaceBrokerGivenReturnedLease()
    {
        // Arrange
        var started = 0;
        var stopped = 0;
        await using var pool = new FitzBrokerPool(1, _ =>
        {
            var id = Interlocked.Increment(ref started);
            return ValueTask.FromResult(new FitzTestBroker(new ClientConfig(new Uri($"ws://127.0.0.1:{4000 + id}/ws")),
                () => { Interlocked.Increment(ref stopped); return ValueTask.CompletedTask; }));
        });
        var first = await pool.RentAsync(TestContext.Current.CancellationToken);
        var firstEndpoint = first.Config.Url;
        await first.DisposeAsync();

        // Act
        await using var next = await pool.RentAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.NotEqual(firstEndpoint, next.Config.Url);
        Assert.Equal(2, started);
        Assert.Equal(1, stopped);
    }

    /// <summary>A failed broker destruction prevents subsequent tests from using the pool.</summary>
    [Fact]
    public async Task ShouldFaultPoolGivenBrokerDestructionFailure()
    {
        // Arrange
        var stopFailure = new IOException("broker cleanup failed");
        await using var pool = new FitzBrokerPool(1, _ => ValueTask.FromResult(new FitzTestBroker(
            new ClientConfig(new Uri("ws://127.0.0.1:4001/ws")), () => ValueTask.FromException(stopFailure))));
        var lease = await pool.RentAsync(TestContext.Current.CancellationToken);

        // Act
        var stopError = await Record.ExceptionAsync(() => lease.DisposeAsync().AsTask());
        var rentError = await Record.ExceptionAsync(() => pool.RentAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Same(stopFailure, stopError);
        Assert.Same(stopFailure, Assert.IsType<InvalidOperationException>(rentError).InnerException);
    }

    /// <summary>A startup failure gives the concurrency slot back.</summary>
    [Fact]
    public async Task ShouldReturnSlotGivenBrokerStartupFailure()
    {
        // Arrange
        var attempts = 0;
        await using var pool = new FitzBrokerPool(1, _ => ++attempts == 1
            ? ValueTask.FromException<FitzTestBroker>(new IOException("startup failed"))
            : ValueTask.FromResult(new FitzTestBroker(new ClientConfig(new Uri("ws://127.0.0.1:4001/ws")),
                static () => ValueTask.CompletedTask)));
        var initialFailure = await Record.ExceptionAsync(() => pool.RentAsync(TestContext.Current.CancellationToken).AsTask());

        // Act
        await using var lease = await pool.RentAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.IsType<IOException>(initialFailure);
        Assert.Equal(2, attempts);
    }
}
