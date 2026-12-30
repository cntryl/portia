namespace Cntryl.Portia;

/// <summary>
///     Covers <see cref="InMemoryRpcClient" /> matching calls to worker registrations the way the Fitz
///     broker does, so a wildcard-routed callable request round-trips in tests as it does in production.
/// </summary>
public sealed class InMemoryRpcClientTests
{
    /// <summary>A slow consumer limits queued replies, and disposal frees a blocked writer.</summary>
    [Fact]
    public async Task ShouldBackpressureAndCancelProducerGivenCallerLeavesFramesUnread()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var rpc = new InMemoryRpcClient();
        var thirdWrite = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var producerEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = await rpc.RegisterWorkerAsync("rpc://test", async (_, writer, deadline) =>
        {
            try
            {
                await writer.SendAsync(new byte[] { 1 }, false, deadline);
                await writer.SendAsync(new byte[] { 2 }, false, deadline);
                var sending = writer.SendAsync(new byte[] { 3 }, false, deadline).AsTask();
                thirdWrite.SetResult(sending);
                await sending;
            }
            finally
            {
                producerEnded.SetResult();
            }
        }, ct: ct);
        var call = rpc.CallStreamingAsync("rpc://test", ReadOnlyMemory<byte>.Empty, ct);

        // Act
        bool hasFirst;
        bool waited;

        await using (var frames = call.GetAsyncEnumerator(ct))
        {
            hasFirst = await frames.MoveNextAsync();
            var sending = await thirdWrite.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            waited = !sending.IsCompleted;
        }

        await producerEnded.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var cancellation = await call.Cancellation.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.True(hasFirst);
        Assert.True(waited);
        Assert.Equal(RpcCancellationOutcome.Forwarded, cancellation);
    }

    /// <summary>Fitz 2 calls carry their budget and complete their cancellation result.</summary>
    [Fact]
    public async Task ShouldExposeCompletionAndBudgetGivenFitzInterface()
    {
#pragma warning disable CA1859 // Exercise the shipped Fitz interface as a consumer would.
        // Arrange
        IRpcClient rpc = new InMemoryRpcClient();
#pragma warning restore CA1859
        TimeSpan? receivedBudget = null;
        await using var worker = await rpc.RegisterWorkerAsync("rpc://test", (request, _, _) =>
        {
            receivedBudget = request.RemainingTime;
            return ValueTask.CompletedTask;
        }, ct: TestContext.Current.CancellationToken);

        // Act
        var call = rpc.CallStreamingAsync("rpc://test", ReadOnlyMemory<byte>.Empty, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        // Assert
        Assert.False(call.Cancellation.IsCompleted);

        await foreach (var _ in call)
        {
        }


        Assert.NotNull(receivedBudget);
        Assert.InRange(receivedBudget.Value, TimeSpan.Zero, TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        Assert.Equal(RpcCancellationOutcome.NotRequested, await call.Cancellation);
    }

    /// <summary>The timeout overload cancels work that exceeds its budget.</summary>
    [Fact]
    public async Task ShouldCancelWorkerGivenExpiredCallBudget()
    {
        // Arrange
        var clock = new ManualTestClock();
        var rpc = new InMemoryRpcClient(clock);
        var started = new TaskCompletionSource<RpcRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;
        await using var worker = await rpc.RegisterWorkerAsync("rpc://test", async (request, _, workerToken) =>
        {
            started.SetResult(request);
            await Task.Delay(Timeout.InfiniteTimeSpan, workerToken);
        }, ct: ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var budget = TimeSpan.FromMinutes(1);
        var call = rpc.CallStreamingAsync("rpc://test", ReadOnlyMemory<byte>.Empty, budget, stop.Token);
        var consumption = Record.ExceptionAsync(async () =>
        {
            await foreach (var _ in call)
            {
            }
        }).AsTask();

        try
        {
            var request = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Act
            clock.Advance(budget);
            var failure = await consumption.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Assert
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
            Assert.Equal(TimeSpan.Zero, request.RemainingTime);
            Assert.Equal(RpcCancellationOutcome.Forwarded,
                await call.Cancellation.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            await stop.CancelAsync();
            _ = await consumption;
        }
    }

    /// <summary>
    ///     Verifies a concrete call reaches a worker registered under a whole-segment wildcard pattern —
    ///     the pattern <see cref="FitzRpcRequestServer" /> registers for a per-tenant request while
    ///     <see cref="FitzRemoteRequestSender" /> calls that request's concrete tenant route.
    /// </summary>
    [Theory]
    [InlineData("rpc://*/orders/place/run")]
    [InlineData("rpc://tenant-a/**")]
    [InlineData("rpc://**/run")]
    [InlineData("rpc://tenant-a/orders/place/run")]
    public async Task ShouldRouteCallGivenConcreteRouteMatchingPattern(string pattern)
    {
        // Arrange
        var rpc = new InMemoryRpcClient();
        string? received = null;
        await using var worker = await rpc.RegisterWorkerAsync(pattern, (request, _, _) =>
        {
            received = request.Route;
            return ValueTask.CompletedTask;
        }, ct: TestContext.Current.CancellationToken);

        // Act
        await foreach (var _ in rpc.CallStreamingAsync("rpc://tenant-a/orders/place/run", ReadOnlyMemory<byte>.Empty, TestContext.Current.CancellationToken))
        {
        }

        // Assert
        Assert.Equal("rpc://tenant-a/orders/place/run", received);
    }

    /// <summary>
    ///     Verifies a wildcard stands for exactly one whole segment, and nothing matches across schemes.
    /// </summary>
    [Theory]
    [InlineData("rpc://*/orders/place")]
    [InlineData("rpc://*/orders/place/run/extra")]
    [InlineData("rpc://tenant*/orders/place/run")]
    [InlineData("rpc://tenant-b/**")]
    [InlineData("queue://*/orders/place/run")]
    public async Task ShouldNotRouteCallGivenNonMatchingPattern(string pattern)
    {
        // Arrange
        var rpc = new InMemoryRpcClient();

        // Act
        await using var worker = await rpc.RegisterWorkerAsync(pattern, (_, _, _) => ValueTask.CompletedTask, ct: TestContext.Current.CancellationToken);

        // Assert
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in rpc.CallStreamingAsync("rpc://tenant-a/orders/place/run", ReadOnlyMemory<byte>.Empty, TestContext.Current.CancellationToken))
            {
            }
        });
    }

    /// <summary>
    ///     Verifies disposing a superseded registration leaves the worker that replaced it in place.
    /// </summary>
    [Fact]
    public async Task ShouldKeepReplacingWorkerGivenSupersededRegistrationDisposed()
    {
        // Arrange
        var rpc = new InMemoryRpcClient();
        var calls = 0;
        var superseded = await rpc.RegisterWorkerAsync("rpc://tenant-a/orders/place/run",
            (_, _, _) => ValueTask.CompletedTask, ct: TestContext.Current.CancellationToken);
        await using var current = await rpc.RegisterWorkerAsync("rpc://tenant-a/orders/place/run", (_, _, _) =>
        {
            calls++;
            return ValueTask.CompletedTask;
        }, ct: TestContext.Current.CancellationToken);

        await superseded.DisposeAsync();

        // Act
        await foreach (var _ in rpc.CallStreamingAsync("rpc://tenant-a/orders/place/run", ReadOnlyMemory<byte>.Empty, TestContext.Current.CancellationToken))
        {
        }

        // Assert
        Assert.Equal(1, calls);
    }

    /// <summary>
    ///     Verifies workers can register, unregister and be called concurrently, as a host's startup
    ///     registrations and a test's calls do.
    /// </summary>
    [Fact]
    public async Task ShouldRegisterAndCallGivenConcurrentWorkers()
    {
        // Arrange
        var rpc = new InMemoryRpcClient();

        // Act
        var exception = await Record.ExceptionAsync(() => Parallel.ForAsync(0, 2000, async (index, ct) =>
        {
            var pattern = $"rpc://tenant/area/resource-{index}/run";
            var registration = await rpc.RegisterWorkerAsync(pattern, (_, _, _) => ValueTask.CompletedTask,
                ct: ct);

            await foreach (var _ in rpc.CallStreamingAsync($"rpc://tenant/area/resource-{index}/run",
                               ReadOnlyMemory<byte>.Empty, ct))
            {
            }


            await registration.DisposeAsync();
        }));

        // Assert
        Assert.Null(exception);
    }
}
