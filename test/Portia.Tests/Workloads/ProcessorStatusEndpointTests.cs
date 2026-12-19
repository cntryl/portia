namespace Cntryl.Portia;

/// <summary>Status endpoint registrations should not retain a task after registration completes.</summary>
public sealed class ProcessorStatusEndpointTests
{
    /// <summary>Returns the endpoint after registration, given an owned workload.</summary>
    [Fact]
    public async Task ShouldReturnRegistrationGivenOwnedWorkload()
    {
        // Arrange
        var endpoint = new Endpoint();
        var registrar = new Registrar(endpoint);

        // Act
        var registration = await ProcessorStatusEndpoint.RegisterAsync(registrar,
            new WorkloadIdentity("processor"), static _ => TimeSpan.FromMilliseconds(1), TimeProvider.System,
            null, TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Same(endpoint, registration);
        Assert.False(endpoint.Disposed);
    }

    /// <summary>Ready endpoints can be held directly until shutdown without a completed task per owner.</summary>
    [Fact]
    public async Task ShouldAvoidPerOwnerTasksGivenSynchronousRegistration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var identity = new WorkloadIdentity("processor");
        var registrar = new Registrar(new Endpoint());
        Func<int, TimeSpan> retry = static _ => TimeSpan.FromSeconds(1);
        _ = await ProcessorStatusEndpoint.RegisterAsync(registrar, identity, retry, TimeProvider.System, null, ct);
        var owners = new List<ValueTask<IAsyncDisposable>>(2_000);
        var before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        for (var i = 0; i < 2_000; i++)
            owners.Add(ProcessorStatusEndpoint.RegisterAsync(registrar, identity, retry, TimeProvider.System, null, ct).Preserve());

        // Assert
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        foreach (var owner in owners)
            await (await owner).DisposeAsync();

        Assert.InRange(allocated, 0, 16_384);
    }

    /// <summary>Does not propagate endpoint cleanup failures, given endpoint disposal.</summary>
    [Fact]
    public async Task ShouldSwallowEndpointDisposalFailureGivenCleanup()
    {
        // Arrange
        var endpoint = new Endpoint(new InvalidOperationException("cleanup failed"));

        // Act
        var failure = await Record.ExceptionAsync(async () =>
            await ProcessorStatusEndpoint.DisposeAsync(ValueTask.FromResult<IAsyncDisposable>(endpoint), null,
                    TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(failure);
        Assert.True(endpoint.Disposed);
    }

    /// <summary>Cancels pending registration, given ownership revocation.</summary>
    [Fact]
    public async Task ShouldCancelPendingRegistrationGivenOwnershipRevocation()
    {
        // Arrange
        using var ownership = new CancellationTokenSource();
        var registrar = new BlockingRegistrar();
        var registration = ProcessorStatusEndpoint.RegisterAsync(registrar,
            new WorkloadIdentity("processor"), static _ => TimeSpan.FromMilliseconds(1), TimeProvider.System,
            null, ownership.Token);

        // Act
        await ownership.CancelAsync();
        var failure = await Record.ExceptionAsync(async () => await registration);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.True(registrar.Entered);
    }

    sealed class Registrar(IAsyncDisposable endpoint) : IProcessorStatusRpcRegistrar
    {
        public ValueTask<IAsyncDisposable> RegisterAsync(WorkloadIdentity workload, CancellationToken ct = default)
            => ValueTask.FromResult(endpoint);
    }

    sealed class Endpoint(Exception? failure = null) : IAsyncDisposable
    {
        internal bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return failure is null ? ValueTask.CompletedTask : ValueTask.FromException(failure);
        }
    }

    sealed class BlockingRegistrar : IProcessorStatusRpcRegistrar
    {
        internal bool Entered { get; private set; }

        public async ValueTask<IAsyncDisposable> RegisterAsync(WorkloadIdentity workload, CancellationToken ct = default)
        {
            Entered = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new Endpoint();
        }
    }
}
