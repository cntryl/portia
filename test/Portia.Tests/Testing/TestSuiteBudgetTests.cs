using Cntryl.Portia.Testing.Xunit;

namespace Cntryl.Portia;

/// <summary>Checks the suite-wide limit shared by test environments.</summary>
public sealed class TestSuiteBudgetTests
{
    /// <summary>A leaked test lease is named without returning its permit during shutdown.</summary>
    [Fact]
    public async Task ShouldReportHolderGivenShutdownTimeout()
    {
        // Arrange
        var budget = new TestSuiteBudget(1);
        var lease = await budget.AcquireAsync("slow test", TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // Act
        var failure = await Record.ExceptionAsync(() => budget.ShutdownAsync(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<TimeoutException>(failure);
        Assert.Contains("slow test", error.Message, StringComparison.Ordinal);
        var shutdown = budget.DisposeAsync().AsTask();
        Assert.False(shutdown.IsCompleted);
        await lease.DisposeAsync();
        await shutdown;
    }

    /// <summary>Disposal wakes waiters but does not finish while a test still holds a permit.</summary>
    [Fact]
    public async Task ShouldWaitForHolderGivenBudgetDisposal()
    {
        // Arrange
        var budget = new TestSuiteBudget(1);
        var lease = await budget.AcquireAsync("holder", TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        var waiting = budget.AcquireAsync("waiter", TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken).AsTask();

        // Act
        var disposal = budget.DisposeAsync().AsTask();

        // Assert
        var failure = await Record.ExceptionAsync(() => waiting);
        Assert.IsType<ObjectDisposedException>(failure);
        Assert.False(disposal.IsCompleted);
        await lease.DisposeAsync();
        await disposal;
    }

    /// <summary>A canceled waiter does not consume a permit.</summary>
    [Fact]
    public async Task ShouldPreservePermitGivenCanceledWaiter()
    {
        // Arrange
        await using var budget = new TestSuiteBudget(1);
        await using var lease = await budget.AcquireAsync("holder", TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        // Act
        var failure = await Record.ExceptionAsync(() => budget.AcquireAsync("waiter", TimeSpan.FromSeconds(2), canceled.Token).AsTask());

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        await lease.DisposeAsync();
        await using var next = await budget.AcquireAsync("next", TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    /// <summary>A second test reports the current holder when the budget is exhausted.</summary>
    [Fact]
    public async Task ShouldReportHolderGivenBudgetTimeout()
    {
        // Arrange
        await using var budget = new TestSuiteBudget(1);
        await using var lease = await budget.AcquireAsync("first test", TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // Act
        var failure = await Record.ExceptionAsync(() => budget.AcquireAsync("second test", TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<TimeoutException>(failure);
        Assert.Contains("first test", error.Message, StringComparison.Ordinal);
        Assert.Contains("second test", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A returned permit becomes available to another test.</summary>
    [Fact]
    public async Task ShouldAllowAnotherTestGivenReturnedBudget()
    {
        // Arrange
        await using var budget = new TestSuiteBudget(1);
        var first = await budget.AcquireAsync("first test", TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await first.DisposeAsync();

        // Act
        await using var second = await budget.AcquireAsync("second test", TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(second);
    }
}
