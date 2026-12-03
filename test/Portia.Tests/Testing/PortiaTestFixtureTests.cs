using Cntryl.Portia.Testing.Xunit;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Checks ownership and host lifecycle in the test fixture.</summary>
public sealed class PortiaTestFixtureTests
{
    /// <summary>A test context exposes the endpoints of its own isolated environment.</summary>
    [Fact]
    public async Task ShouldExposeEndpointsGivenIsolatedEnvironment()
    {
        // Arrange
        var host = new RecordingHost([]);
        var endpoints = new ManagedTestEndpoints("test-connection", new Uri("ws://127.0.0.1:1/ws"));
        await using var fixture = new PortiaTestFixture(1, TimeSpan.FromSeconds(5), _ =>
            ValueTask.FromResult(new PortiaTestEnvironment(host, () => ValueTask.CompletedTask, endpoints)));

        // Act
        var test = await fixture.CreateTestAsync("first", TestContext.Current.CancellationToken);
        var connection = test.Endpoints!.CassieConnectionString;
        await test.DisposeAsync();

        // Assert
        Assert.Equal("test-connection", connection);
    }

    /// <summary>Timed-out startup does not release resources while cancellation callbacks are active.</summary>
    [Fact]
    public async Task ShouldRetainResourcesGivenCancellationCallbackStillRunning()
    {
        // Arrange
        var calls = new List<string>();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new RecordingHost(calls, startGate: start, entered: entered, onStart: token =>
            token.Register(() =>
            {
                callbackStarted.TrySetResult();
                callbackRelease.Task.GetAwaiter().GetResult();
            }));
        var fixture = new PortiaTestFixture(1, TimeSpan.FromSeconds(1), _ =>
            ValueTask.FromResult(new PortiaTestEnvironment(host, () =>
            {
                calls.Add("release");
                return ValueTask.CompletedTask;
            })));
        var first = fixture.CreateTestAsync("first", TestContext.Current.CancellationToken).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        var timeout = await Record.ExceptionAsync(() => first);
        await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        start.TrySetResult();
        var waitingError = await Record.ExceptionAsync(() => fixture.CreateTestAsync("second", TestContext.Current.CancellationToken).AsTask());
        var releasedEarly = calls.Contains("release", StringComparer.Ordinal);
        callbackRelease.TrySetResult();
        await fixture.ShutdownAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        _ = Assert.IsType<TimeoutException>(timeout);
        _ = Assert.IsType<TimeoutException>(waitingError);
        Assert.False(releasedEarly);
        Assert.Equal(["start", "stop", "dispose", "release"], calls);
    }

    /// <summary>A test waiting for worker shutdown retains its suite permit.</summary>
    [Fact]
    public async Task ShouldRetainPermitGivenHostStillStopping()
    {
        // Arrange
        var calls = new List<string>();
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new RecordingHost(calls, stopGate: stop, stopEntered: entered);
        await using var fixture = new PortiaTestFixture(1, TimeSpan.FromSeconds(1), _ =>
            ValueTask.FromResult(new PortiaTestEnvironment(host, () =>
            {
                calls.Add("release");
                return ValueTask.CompletedTask;
            })));
        var test = await fixture.CreateTestAsync("first", TestContext.Current.CancellationToken);
        var disposal = test.DisposeAsync().AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        var error = await Record.ExceptionAsync(() => fixture.CreateTestAsync("second", TestContext.Current.CancellationToken).AsTask());
        stop.TrySetResult();
        await disposal;

        // Assert
        var timeout = Assert.IsType<TimeoutException>(error);
        Assert.Contains("first", timeout.Message, StringComparison.Ordinal);
        Assert.Equal(["start", "stop", "dispose", "release"], calls);
    }

    /// <summary>A timed-out startup retains its budget until the uncooperative host has stopped.</summary>
    [Fact]
    public async Task ShouldRetainPermitGivenUncooperativeStartup()
    {
        // Arrange
        var calls = new List<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new RecordingHost(calls, startGate: gate, entered: entered);
        var fixture = new PortiaTestFixture(1, TimeSpan.FromSeconds(1), _ =>
            ValueTask.FromResult(new PortiaTestEnvironment(host, () =>
            {
                calls.Add("release");
                return ValueTask.CompletedTask;
            })));
        var first = fixture.CreateTestAsync("first", TestContext.Current.CancellationToken).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        var startupError = await Record.ExceptionAsync(() => first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var waitingError = await Record.ExceptionAsync(() => fixture.CreateTestAsync("second", TestContext.Current.CancellationToken).AsTask());
        gate.TrySetResult();

        if (!first.IsFaulted && !first.IsCanceled)
            await (await first).DisposeAsync();

        await fixture.ShutdownAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        var startupTimeout = Assert.IsType<TimeoutException>(startupError);
        Assert.Contains("startup", startupTimeout.Message, StringComparison.OrdinalIgnoreCase);
        var budgetTimeout = Assert.IsType<TimeoutException>(waitingError);
        Assert.Contains("first", budgetTimeout.Message, StringComparison.Ordinal);
        Assert.Equal(["start", "stop", "dispose", "release"], calls);
    }

    /// <summary>Returning a test stops its host before releasing its owned services.</summary>
    [Fact]
    public async Task ShouldStopHostBeforeReleasingResourcesGivenCompletedTest()
    {
        // Arrange
        var calls = new List<string>();
        var host = new RecordingHost(calls);
        await using var fixture = new PortiaTestFixture(1, TimeSpan.FromSeconds(5), _ =>
            ValueTask.FromResult(new PortiaTestEnvironment(host, () =>
            {
                calls.Add("release");
                return ValueTask.CompletedTask;
            })));

        // Act
        var test = await fixture.CreateTestAsync("first", TestContext.Current.CancellationToken);
        var services = test.Services;
        await test.DisposeAsync();

        // Assert
        Assert.NotNull(services);
        Assert.Equal(["start", "stop", "dispose", "release"], calls);
    }

    /// <summary>A failed host startup cleans up the partially started environment.</summary>
    [Fact]
    public async Task ShouldCleanUpGivenHostStartupFailure()
    {
        // Arrange
        var calls = new List<string>();
        var host = new RecordingHost(calls, failStart: true);
        await using var fixture = new PortiaTestFixture(1, TimeSpan.FromSeconds(5), _ =>
            ValueTask.FromResult(new PortiaTestEnvironment(host, () =>
            {
                calls.Add("release");
                return ValueTask.CompletedTask;
            })));

        // Act
        var error = await Record.ExceptionAsync(() => fixture.CreateTestAsync("first", TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(["start", "stop", "dispose", "release"], calls);
    }

    sealed class RecordingHost(
        List<string> calls,
        bool failStart = false,
        TaskCompletionSource? startGate = null,
        TaskCompletionSource? entered = null,
        TaskCompletionSource? stopGate = null,
        TaskCompletionSource? stopEntered = null,
        Action<CancellationToken>? onStart = null
    ) : IHost
    {
        readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();

        public IServiceProvider Services => _services;

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            calls.Add("start");
            onStart?.Invoke(cancellationToken);
            entered?.TrySetResult();
            return failStart ? Task.FromException(new InvalidOperationException("startup failed")) : startGate?.Task ?? Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            calls.Add("stop");
            stopEntered?.TrySetResult();
            return stopGate?.Task ?? Task.CompletedTask;
        }

        public void Dispose()
        {
            calls.Add("dispose");
            _services.Dispose();
        }
    }
}
