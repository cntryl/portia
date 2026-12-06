using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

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

    /// <summary>A full pending table admits another key on the ordinary path and keeps the tracked load shared.</summary>
    [Fact]
    public async Task ShouldBypassUntrackedKeysGivenPendingCapacity()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new ConcurrentQueue<string>();
        using var meter = Observe("test-bypass", operations);
        var services = new ServiceCollection();
        _ = services.AddPortia().AddLocalReadCache<string, string>("test-bypass", new LocalReadCacheOptions(2, 1, TimeSpan.FromMinutes(1)),
            (_, key, _) => key == "pending" ? new ValueTask<string?>(release.Task) : ValueTask.FromResult<string?>(key));
        await using var host = services.BuildServiceProvider();
        var cache = host.GetRequiredKeyedService<LocalReadCache<string, string>>("test-bypass");
        var pending = cache.GetAsync("pending", ct).AsTask();

        // Act
        var joined = cache.GetAsync("pending", ct).AsTask();
        var first = await cache.GetAsync("other", ct);
        var second = await cache.GetAsync("other", ct);
        release.SetResult("pending");
        var results = await Task.WhenAll(pending, joined);

        // Assert
        Assert.Equal("other", first);
        Assert.Equal(first, second);
        Assert.Equal(["pending", "pending"], results);
        Assert.Equal(["miss", "shared-load", "bypass", "bypass"], operations);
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
}
