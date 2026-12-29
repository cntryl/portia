using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Exercises completion when requesting a worker drain causes a cancellation failure.</summary>
public sealed class PortiaWorkerDrainTests
{
    /// <summary>A cancellation callback failure cannot complete drain before ownership cleanup.</summary>
    [Fact]
    public async Task ShouldJoinOwnershipCleanupGivenCancellationCallbackThrows()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var drain = new PortiaWorkerDrain();
        var signaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFailure = new InvalidOperationException("Cancellation callback failed.");
        using var registration = drain.Token.Register(() =>
        {
            signaled.TrySetResult();
            throw callbackFailure;
        });

        // Act
        var draining = drain.DrainAsync(ct);
        await signaled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var beforeCleanup = await Record.ExceptionAsync(() => draining.WaitAsync(TimeSpan.FromMilliseconds(200), ct));
        var joining = drain.DrainAsync(ct);
        drain.Complete(null);
        var afterCleanup = await Record.ExceptionAsync(() => draining);
        var joinedFailure = await Record.ExceptionAsync(() => joining);

        // Assert
        Assert.IsType<TimeoutException>(beforeCleanup);
        Assert.Same(callbackFailure, Assert.Single(Assert.IsType<AggregateException>(afterCleanup).Flatten().InnerExceptions));
        Assert.Same(afterCleanup, joinedFailure);
    }

    /// <summary>Diagnostics cannot interrupt the join or hide the participant that failed first.</summary>
    [Fact]
    public async Task ShouldJoinParticipantsGivenCancellationAndLoggingFail()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new InvalidOperationException("The monitor failed.");
        var callbackFailure = new InvalidOperationException("A participant cancellation callback failed.");
        var loggingFailure = new IOException("The logging sink failed.");
        var peerFailure = new IOException("Ownership cleanup failed.");
        var logger = new ThrowingLogger(loggingFailure);

        // Act
        var running = WorkerParticipants.RunAsync(logger, ct, WaitForCleanupAsync, _ => Task.FromException(original));
        Exception? beforeCleanup;

        try
        {
            await canceling.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            beforeCleanup = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromMilliseconds(200), ct));
        }
        finally
        {
            release.TrySetResult();
        }

        var afterCleanup = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.IsType<TimeoutException>(beforeCleanup);
        Assert.Same(original, afterCleanup);
        var secondary = Assert.IsType<AggregateException>(ProcessorFailureException.RecordedCleanup(original))
            .Flatten().InnerExceptions;
        Assert.Contains(callbackFailure, secondary);
        Assert.Contains(loggingFailure, secondary);
        Assert.Contains(peerFailure, secondary);

        async Task WaitForCleanupAsync(CancellationToken stop)
        {
            using var callback = stop.Register(() =>
            {
                canceling.TrySetResult();
                throw callbackFailure;
            });
            await release.Task;
            throw peerFailure;
        }
    }

    /// <summary>A participant that throws before returning a task still causes its peers to stop.</summary>
    [Fact]
    public async Task ShouldJoinParticipantsGivenOneThrowsSynchronouslyDuringStartup()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new InvalidOperationException("A participant could not start.");

        // Act
        var running = WorkerParticipants.RunAsync(null, ct, WaitForCleanupAsync, _ => throw original);
        Exception? beforeCleanup;

        try
        {
            beforeCleanup = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromMilliseconds(200), ct));
        }
        finally
        {
            release.TrySetResult();
        }

        var cancellationRequested = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var afterCleanup = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.IsType<TimeoutException>(beforeCleanup);
        Assert.True(cancellationRequested);
        Assert.Same(original, afterCleanup);

        async Task WaitForCleanupAsync(CancellationToken stop)
        {
            await release.Task;
            stopped.TrySetResult(stop.IsCancellationRequested);
        }
    }

    sealed class ThrowingLogger(Exception failure) : ILogger
    {
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => throw failure;
    }
}
