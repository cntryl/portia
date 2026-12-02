using Cntryl.Portia.Fitz.Testing;

namespace Cntryl.Portia;

/// <summary>Exercises test-owned broker isolation without requiring a process runner.</summary>
public sealed class FitzBrokerPoolTests
{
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
