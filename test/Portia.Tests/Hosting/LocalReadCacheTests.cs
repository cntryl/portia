using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises the named cache through application DI.</summary>
public sealed class LocalReadCacheTests
{
    /// <summary>Canceling the first waiter leaves a shared scoped load running for the others.</summary>
    [Fact]
    public async Task ShouldShareLoadGivenConcurrentWaitersAndOneCancellation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = 0;
        var loads = 0;
        var services = new ServiceCollection();
        _ = services.AddScoped(_ => new ScopedProbe(() => Interlocked.Increment(ref disposed)));
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-shared", new LocalReadCacheOptions(1, 1, TimeSpan.Zero),
            (scope, key, token) =>
            {
                _ = scope.GetRequiredService<ScopedProbe>();
                _ = Interlocked.Increment(ref loads);
                return new ValueTask<string?>(release.Task.WaitAsync(token));
            });
        await using var host = services.BuildServiceProvider(validateScopes: true);
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-shared");

        // Act
        var first = cache.GetAsync("key", caller.Token).AsTask();
        var second = cache.GetAsync("key", ct).AsTask();
        await caller.CancelAsync();
        var cancellation = await Record.ExceptionAsync(() => first);
        release.SetResult("value");
        var value = await second;
        var sharedLoads = Volatile.Read(ref loads);
        var next = await cache.GetAsync("key", ct);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(cancellation);
        Assert.Equal("value", value);
        Assert.Equal("value", next);
        Assert.Equal(1, sharedLoads);
        Assert.Equal(2, loads);
        Assert.Equal(2, disposed);
    }

    /// <summary>A full pending table keeps additional scoped loads behind the configured admission limit.</summary>
    [Fact]
    public async Task ShouldBoundOverflowGivenPendingCapacity()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new ConcurrentQueue<string>();
        var loads = new ConcurrentQueue<string>();
        using var meter = Observe("test-bypass", operations);
        var services = new ServiceCollection();
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-bypass", new LocalReadCacheOptions(2, 1, TimeSpan.FromMinutes(1)),
            (_, key, _) =>
            {
                loads.Enqueue(key);

                if (key == "pending")
                {
                    _ = started.TrySetResult();
                    return new ValueTask<string?>(release.Task);
                }

                return ValueTask.FromResult<string?>(key);
            });
        await using var host = services.BuildServiceProvider();
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-bypass");
        var pending = cache.GetAsync("pending", ct).AsTask();
        await started.Task.WaitAsync(ct);

        // Act
        var joined = cache.GetAsync("pending", ct).AsTask();
        var first = cache.GetAsync("other", ct).AsTask();
        var second = cache.GetAsync("third", ct).AsTask();
        var secondCompletedBeforeRelease = second.IsCompleted;
        var loadsBeforeRelease = loads.ToArray();
        release.SetResult("pending");
        var results = await Task.WhenAll(pending, joined, first);
        var overload = await Record.ExceptionAsync(() => second);

        // Assert
        Assert.True(secondCompletedBeforeRelease);
        Assert.Equal(["pending"], loadsBeforeRelease);
        Assert.Equal(["pending", "pending", "other"], results);
        Assert.Equal("test-bypass", Assert.IsType<LocalReadCacheCapacityException>(overload).CacheName);
        Assert.Equal(["pending", "other"], loads);
        Assert.Equal(["miss", "shared-load", "bypass", "capacity-rejected"], operations);
    }

    /// <summary>A shared miss cannot retain an unbounded number of waiting callers.</summary>
    [Fact]
    public async Task ShouldBoundSharedWaitersGivenPendingCapacity()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new ConcurrentQueue<string>();
        var loads = 0;
        using var meter = Observe("test-shared-waiters", operations);
        var services = new ServiceCollection();
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-shared-waiters",
            new LocalReadCacheOptions(1, 1, TimeSpan.Zero),
            (_, _, _) =>
            {
                _ = Interlocked.Increment(ref loads);
                _ = started.TrySetResult();
                return new ValueTask<string?>(release.Task);
            });
        await using var host = services.BuildServiceProvider();
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-shared-waiters");
        var owner = cache.GetAsync("key", ct).AsTask();
        await started.Task.WaitAsync(ct);

        // Act
        var firstWaiter = cache.GetAsync("key", ct).AsTask();
        var rejectedWaiter = cache.GetAsync("key", ct).AsTask();
        var rejectedBeforeRelease = rejectedWaiter.IsCompleted;
        release.SetResult("value");
        var results = await Task.WhenAll(owner, firstWaiter);
        var rejection = await Record.ExceptionAsync(() => rejectedWaiter);

        // Assert
        Assert.True(rejectedBeforeRelease);
        Assert.Equal(["value", "value"], results);
        Assert.Equal("test-shared-waiters", Assert.IsType<LocalReadCacheCapacityException>(rejection).CacheName);
        Assert.Equal(1, loads);
        Assert.Equal(["miss", "shared-load", "capacity-rejected"], operations);
    }

    /// <summary>Application shutdown cancels an active shared load and releases its scoped resources.</summary>
    [Fact]
    public async Task ShouldCancelSharedLoadGivenApplicationShutdown()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stopping = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = 0;
        var services = new ServiceCollection();
        _ = services.AddSingleton<IHostApplicationLifetime>(new TestApplicationLifetime(stopping.Token));
        _ = services.AddScoped(_ => new ScopedProbe(() => Interlocked.Increment(ref disposed)));
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-shutdown",
            new LocalReadCacheOptions(1, 1, TimeSpan.Zero),
            async (scope, _, token) =>
            {
                scope.GetRequiredService<ScopedProbe>();
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            });
        await using var host = services.BuildServiceProvider(validateScopes: true);
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-shutdown");
        var pending = cache.GetAsync("key", ct).AsTask();
        await started.Task.WaitAsync(ct);

        // Act
        await stopping.CancelAsync();
        var shutdown = await Record.ExceptionAsync(() => pending);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(shutdown);
        Assert.Equal(1, disposed);
    }

    /// <summary>Shutdown revokes a queued bypass before the running load returns its permit.</summary>
    [Fact]
    public async Task ShouldCancelOverflowBeforeAdmissionGivenHostShutdown()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stopping = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = new ConcurrentQueue<string>();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IHostApplicationLifetime>(new TestApplicationLifetime(stopping.Token));
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-overflow-stop",
            new LocalReadCacheOptions(1, 1, TimeSpan.Zero), (_, key, _) =>
            {
                loads.Enqueue(key);
                started.TrySetResult();
                return new ValueTask<string?>(release.Task);
            });
        await using var host = services.BuildServiceProvider();
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-overflow-stop");
        var pending = cache.GetAsync("pending", ct).AsTask();
        await started.Task.WaitAsync(ct);
        var queued = cache.GetAsync("queued", ct).AsTask();

        // Act
        await stopping.CancelAsync();
        var failure = await Record.ExceptionAsync(() => queued.WaitAsync(TimeSpan.FromSeconds(2), ct));
        release.SetResult("late");
        var canceled = await Record.ExceptionAsync(() => pending);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.IsAssignableFrom<OperationCanceledException>(canceled);
        Assert.Equal(["pending"], loads);
    }

    /// <summary>Disposing the provider must not destroy admission while an owned scope is still unwinding.</summary>
    [Fact]
    public async Task ShouldDrainActiveScopesGivenCacheDisposalDuringLoad()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = 0;
        var services = new ServiceCollection();
        _ = services.AddScoped(_ => new ScopedProbe(() => Interlocked.Increment(ref disposed)));
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-drain",
            new LocalReadCacheOptions(1, 1, TimeSpan.FromMinutes(1)), (scope, _, _) =>
            {
                _ = scope.GetRequiredService<ScopedProbe>();
                started.TrySetResult();
                return new ValueTask<string?>(release.Task);
            });
        var host = services.BuildServiceProvider(validateScopes: true);
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-drain");
        var pending = cache.GetAsync("pending", ct).AsTask();
        await started.Task.WaitAsync(ct);

        // Act
        var closing = host.DisposeAsync().AsTask();
        var drainedBeforeRelease = closing.IsCompleted;
        release.SetResult("late");
        await closing.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var failure = await Record.ExceptionAsync(() => pending);
        var late = await Record.ExceptionAsync(() => cache.GetAsync("pending", ct).AsTask());

        // Assert
        Assert.False(drainedBeforeRelease);
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.IsType<ObjectDisposedException>(late);
        Assert.Equal(1, disposed);
    }

    /// <summary>Host cancellation while releasing an asynchronous scope invalidates the load.</summary>
    [Fact]
    public async Task ShouldCancelReadGivenShutdownDuringScopeCleanup()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stopping = new CancellationTokenSource();
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IHostApplicationLifetime>(new TestApplicationLifetime(stopping.Token));
        _ = services.AddScoped(_ => new AsyncProbe(disposing, release.Task));
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-cleanup",
            new LocalReadCacheOptions(1, 1, TimeSpan.FromMinutes(1)), (scope, key, _) =>
            {
                scope.GetRequiredService<AsyncProbe>();
                return ValueTask.FromResult<string?>(key);
            });
        await using var host = services.BuildServiceProvider(validateScopes: true);
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-cleanup");
        var pending = cache.GetAsync("pending", ct).AsTask();
        await disposing.Task.WaitAsync(ct);

        // Act
        await stopping.CancelAsync();
        release.SetResult();
        var failure = await Record.ExceptionAsync(() => pending);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
    }

    /// <summary>Expiry starts with the first load and a read never extends the deadline.</summary>
    [Fact]
    public async Task ShouldReloadGivenAbsoluteAgeFromLoadStart()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        var operations = new ConcurrentQueue<string>();
        using var meter = Observe("test-expiry", operations);
        var services = new ServiceCollection();
        _ = services.AddSingleton<TimeProvider>(clock);
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-expiry", new LocalReadCacheOptions(1, 1, TimeSpan.FromSeconds(10)),
            (_, _, _) =>
            {
                _ = started.TrySetResult();
                return ++loads == 1 ? new ValueTask<string?>(first.Task) : ValueTask.FromResult<string?>("new");
            });
        await using var host = services.BuildServiceProvider();
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-expiry");
        var initial = cache.GetAsync("key", ct).AsTask();
        await started.Task.WaitAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(8));
        first.SetResult("old");
        _ = await initial;

        // Act
        var retained = await cache.GetAsync("key", ct);
        clock.Advance(TimeSpan.FromSeconds(2));
        var refreshed = await cache.GetAsync("key", ct);

        // Assert
        Assert.Equal("old", retained);
        Assert.Equal("new", refreshed);
        Assert.Equal(2, loads);
        Assert.Equal(["miss", "hit", "eviction", "miss"], operations);
    }

    /// <summary>Empty and unsuccessful lookups leave the key available to load again.</summary>
    [Theory]
    [InlineData("absent")]
    [InlineData("fault")]
    [InlineData("canceled")]
    public async Task ShouldReloadGivenPriorLoadWithoutValue(string outcome)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var loads = 0;
        var services = new ServiceCollection();
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-retry", new LocalReadCacheOptions(1, 1, TimeSpan.FromMinutes(1)),
            (_, _, _) => ++loads > 1 ? ValueTask.FromResult<string?>("ready") : outcome switch
            {
                "fault" => ValueTask.FromException<string?>(new TimeoutException("lookup failed")),
                "canceled" => ValueTask.FromCanceled<string?>(new CancellationToken(canceled: true)),
                _ => ValueTask.FromResult<string?>(null)
            });
        await using var host = services.BuildServiceProvider();
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-retry");
        string? first = null;

        // Act
        var failure = await Record.ExceptionAsync(async () => first = await cache.GetAsync("key", ct));
        var next = await cache.GetAsync("key", ct);

        // Assert
        Assert.Null(first);

        if (outcome == "fault")
            Assert.Equal("lookup failed", Assert.IsType<TimeoutException>(failure).Message);
        else if (outcome == "canceled")
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
        else
            Assert.Null(failure);

        Assert.Equal("ready", next);
        Assert.Equal(2, loads);
    }

    /// <summary>A failing observer cannot interrupt a cache fill or leave its key pending.</summary>
    [Fact]
    public async Task ShouldLoadGivenMetricListenerThrows()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-observer-failure",
            new LocalReadCacheOptions(1, 1, TimeSpan.Zero),
            static (_, key, _) => ValueTask.FromResult<string?>(key));
        await using var host = services.BuildServiceProvider();
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-observer-failure");
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.read_cache.operation")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(static (_, _, tags, _) =>
        {
            foreach (var (key, value) in tags)
            {
                if (key == "portia.cache.name" && value is "test-observer-failure")
                    throw new InvalidOperationException("The metrics collector failed.");
            }
        });
        listener.Start();
        string? value = null;

        // Act
        var error = await Record.ExceptionAsync(async () => value = await cache.GetAsync("key", ct));

        // Assert
        Assert.Null(error);
        Assert.Equal("key", value);
    }

    static MeterListener Observe(string name, ConcurrentQueue<string> operations)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.read_cache.operation")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? cache = null;
            string? operation = null;

            foreach (var (key, value) in tags)
            {
                if (key == "portia.cache.name")
                    cache = value as string;

                if (key == "portia.operation")
                    operation = value as string;
            }

            if (cache == name && operation is not null)
                operations.Enqueue(operation);
        });
        listener.Start();
        return listener;
    }

    sealed class ScopedProbe(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    sealed class AsyncProbe(TaskCompletionSource disposing, Task release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            disposing.SetResult();
            return new ValueTask(release);
        }
    }

    sealed class TestApplicationLifetime(CancellationToken stopping) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
