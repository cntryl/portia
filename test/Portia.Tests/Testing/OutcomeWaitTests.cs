namespace Cntryl.Portia;

/// <summary>Verifies waiting for observable application outcomes.</summary>
public sealed class OutcomeWaitTests
{
    /// <summary>Returns the first observation that meets the predicate.</summary>
    [Fact]
    public async Task ShouldReturnCompletedValueGivenPendingObservation()
    {
        // Arrange
        var balances = new Queue<int>([500, 625]);

        // Act
        var balance = await PortiaTest.WaitForOutcomeAsync("balance", _ => ValueTask.FromResult(balances.Dequeue()),
            observed => observed == 625, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(625, balance);
        Assert.Empty(balances);
    }

    /// <summary>A timeout names the expected outcome and the last observed value.</summary>
    [Fact]
    public async Task ShouldReportLastObservationGivenTimeout()
    {
        // Arrange
        var first = true;
        async ValueTask<int> Observe(CancellationToken ct)
        {
            if (first)
            {
                first = false;
                return 500;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 625;
        }

        // Act
        var error = await Record.ExceptionAsync(() => PortiaTest.WaitForOutcomeAsync("account balance to reach 625",
            Observe, observation => observation == 625, TimeSpan.FromMilliseconds(300),
            TestContext.Current.CancellationToken).AsTask());

        // Assert
        var timeout = Assert.IsType<TimeoutException>(error);
        Assert.Contains("account balance to reach 625", timeout.Message, StringComparison.Ordinal);
        Assert.Contains("500", timeout.Message, StringComparison.Ordinal);
    }

    /// <summary>An observation can finish with a child token before the wait starts awaiting it.</summary>
    [Fact]
    public async Task ShouldReportLastObservationGivenDeadlineCanceledLinkedRead()
    {
        // Arrange
        var first = true;
        var childToken = CancellationToken.None;
        ValueTask<int> Observe(CancellationToken ct)
        {
            if (first)
            {
                first = false;
                return ValueTask.FromResult(500);
            }

            using var child = CancellationTokenSource.CreateLinkedTokenSource(ct);
            childToken = child.Token;

            if (!childToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException("The observation's child token never canceled.");

            return ValueTask.FromCanceled<int>(childToken);
        }

        // Act
        var error = await Record.ExceptionAsync(() => PortiaTest.WaitForOutcomeAsync("balance",
            Observe, balance => balance == 625, TimeSpan.FromMilliseconds(500),
            TestContext.Current.CancellationToken).AsTask());

        // Assert
        var timeout = Assert.IsType<TimeoutException>(error);
        Assert.Contains("Last observation: 500", timeout.Message, StringComparison.Ordinal);
        Assert.True(childToken.CanBeCanceled);
        Assert.Equal(childToken, Assert.IsAssignableFrom<OperationCanceledException>(timeout.InnerException).CancellationToken);
    }

    /// <summary>Caller cancellation ends an in-flight observation.</summary>
    [Fact]
    public async Task ShouldPropagateCancellationGivenCanceledWait()
    {
        // Arrange
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<int> Observe(CancellationToken ct)
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 1;
        }

        // Act
        var wait = PortiaTest.WaitForOutcomeAsync("balance", Observe, observed => observed > 0, ct: caller.Token).AsTask();
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await caller.CancelAsync();
        var error = await Record.ExceptionAsync(() => wait);

        // Assert
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
    }

    /// <summary>A failed read propagates its original exception.</summary>
    [Fact]
    public async Task ShouldPropagateReadErrorGivenUnexpectedFailure()
    {
        // Arrange
        var failure = new InvalidOperationException("provider failed");

        // Act
        var error = await Record.ExceptionAsync(() => PortiaTest.WaitForOutcomeAsync("balance",
            _ => ValueTask.FromException<int>(failure), observed => observed > 0,
            ct: TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Same(failure, error);
    }
}
