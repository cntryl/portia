using Cntryl.Portia.Testing.Xunit;

namespace Cntryl.Portia;

/// <summary>Verifies isolated resources can be shared by parallel test fixtures safely.</summary>
public sealed class TestResourcePoolTests
{
    /// <summary>A test receives an available resource from the assembly-owned pool.</summary>
    [Fact]
    public async Task ShouldRentAvailableResourceGivenPool()
    {
        // Arrange
        var resource = new object();
        await using var pool = new TestResourcePool<object>([resource],
            static (_, _) => ValueTask.CompletedTask, static _ => ValueTask.CompletedTask);

        // Act
        await using var lease = await pool.RentAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Same(resource, lease.Resource);
    }

    /// <summary>A waiting test can cancel without losing the resource.</summary>
    [Fact]
    public async Task ShouldPreserveResourceGivenCanceledWaiter()
    {
        // Arrange
        var resource = new object();
        await using var pool = new TestResourcePool<object>([resource],
            static (_, _) => ValueTask.CompletedTask, static _ => ValueTask.CompletedTask);
        var first = await pool.RentAsync(TestContext.Current.CancellationToken);
        using var canceled = new CancellationTokenSource();
        var waiting = pool.RentAsync(canceled.Token).AsTask();

        // Act
        canceled.Cancel();
        var failure = await Record.ExceptionAsync(() => waiting);
        await first.DisposeAsync();
        await using var next = await pool.RentAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Same(resource, next.Resource);
    }

    /// <summary>A failed reset cannot hand contaminated state to a later test.</summary>
    [Fact]
    public async Task ShouldFailWaitersGivenResetFailure()
    {
        // Arrange
        var resetFailure = new InvalidOperationException("reset failed");
        await using var pool = new TestResourcePool<object>([new object()],
            (_, _) => ValueTask.FromException(resetFailure), static _ => ValueTask.CompletedTask);
        var first = await pool.RentAsync(TestContext.Current.CancellationToken);
        var waiting = pool.RentAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        var failure = await Record.ExceptionAsync(() => first.DisposeAsync().AsTask());
        var waitingFailure = await Record.ExceptionAsync(() => waiting);

        // Assert
        Assert.Same(resetFailure, failure);
        var unavailable = Assert.IsType<InvalidOperationException>(waitingFailure);
        Assert.Same(resetFailure, unavailable.InnerException);
    }

    /// <summary>The pool does not dispose resources while a test still holds one.</summary>
    [Fact]
    public async Task ShouldWaitForLeaseGivenPoolDisposal()
    {
        // Arrange
        var disposed = false;
        var pool = new TestResourcePool<object>([new object()], static (_, _) => ValueTask.CompletedTask,
            _ => { disposed = true; return ValueTask.CompletedTask; });
        var lease = await pool.RentAsync(TestContext.Current.CancellationToken);

        // Act
        var disposal = pool.DisposeAsync().AsTask();
        var disposedWhileHeld = disposed;
        await lease.DisposeAsync();
        await disposal;

        // Assert
        Assert.False(disposedWhileHeld);
        Assert.True(disposed);
    }

    /// <summary>A stuck lease does not keep idle resources alive after pool shutdown begins.</summary>
    [Fact]
    public async Task ShouldDisposeIdleResourcesGivenHeldLease()
    {
        // Arrange
        var held = new object();
        var idle = new object();
        var idleDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new List<object>();
        var pool = new TestResourcePool<object>([held, idle], static (_, _) => ValueTask.CompletedTask, resource =>
        {
            lock (disposed)
                disposed.Add(resource);

            if (ReferenceEquals(resource, idle))
                idleDisposed.TrySetResult();

            return ValueTask.CompletedTask;
        });
        var lease = await pool.RentAsync(TestContext.Current.CancellationToken);

        // Act
        var disposal = pool.DisposeAsync().AsTask();
        await idleDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var disposedWhileHeld = disposed.ToArray();
        await lease.DisposeAsync();
        await disposal;

        // Assert
        Assert.Equal([idle], disposedWhileHeld);
        Assert.Equal([idle, held], disposed);
    }

    /// <summary>A resource is unavailable until its reset has completed.</summary>
    [Fact]
    public async Task ShouldWaitForResetGivenReturnedLease()
    {
        // Arrange
        var resetStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishReset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new TestResourcePool<object>([new object()], async (_, _) =>
        {
            resetStarted.TrySetResult();
            await finishReset.Task;
        }, static _ => ValueTask.CompletedTask);
        var lease = await pool.RentAsync(TestContext.Current.CancellationToken);
        var returning = lease.DisposeAsync().AsTask();
        await resetStarted.Task;
        var waiting = pool.RentAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        var wasWaitingDuringReset = !waiting.IsCompleted;
        finishReset.TrySetResult();
        await returning;
        await using var next = await waiting;

        // Assert
        Assert.True(wasWaitingDuringReset);
        Assert.Same(lease.Resource, next.Resource);
    }

    /// <summary>Disposing a lease more than once must not add duplicate availability.</summary>
    [Fact]
    public async Task ShouldReturnOnlyOnceGivenRepeatedDisposal()
    {
        // Arrange
        var resets = 0;
        await using var pool = new TestResourcePool<object>([new object()], (_, _) =>
        {
            Interlocked.Increment(ref resets);
            return ValueTask.CompletedTask;
        }, static _ => ValueTask.CompletedTask);
        var lease = await pool.RentAsync(TestContext.Current.CancellationToken);

        // Act
        await Task.WhenAll(lease.DisposeAsync().AsTask(), lease.DisposeAsync().AsTask());

        // Assert
        Assert.Equal(1, resets);
    }

    /// <summary>Pool shutdown wakes tests that are waiting for an unavailable resource.</summary>
    [Fact]
    public async Task ShouldWakeWaitersGivenPoolDisposal()
    {
        // Arrange
        var pool = new TestResourcePool<object>([new object()], static (_, _) => ValueTask.CompletedTask,
            static _ => ValueTask.CompletedTask);
        var lease = await pool.RentAsync(TestContext.Current.CancellationToken);
        var waiting = pool.RentAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        var disposal = pool.DisposeAsync().AsTask();
        var failure = await Record.ExceptionAsync(() => waiting);
        await lease.DisposeAsync();
        await disposal;

        // Assert
        Assert.IsType<ObjectDisposedException>(failure);
    }

    /// <summary>Every resource receives a disposal attempt even if another disposal fails.</summary>
    [Fact]
    public async Task ShouldDisposeRemainingResourcesGivenDisposalFailure()
    {
        // Arrange
        var first = new object();
        var second = new object();
        var disposed = new List<object>();
        var pool = new TestResourcePool<object>([first, second], static (_, _) => ValueTask.CompletedTask,
            resource =>
            {
                disposed.Add(resource);
                return ReferenceEquals(resource, first)
                    ? ValueTask.FromException(new InvalidOperationException("disposal failed"))
                    : ValueTask.CompletedTask;
            });

        // Act
        var failure = await Record.ExceptionAsync(() => pool.DisposeAsync().AsTask());

        // Assert
        Assert.IsType<AggregateException>(failure);
        Assert.Equal(new[] { first, second }, disposed);
    }
}
