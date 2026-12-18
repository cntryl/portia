namespace Cntryl.Portia;

/// <summary>Operational notifications share the worker's resource admission budget.</summary>
public sealed class OperationalBlockNotificationAdmissionTests
{
    /// <summary>A tiny worker starts no more block callbacks than its configured concurrency.</summary>
    [Fact]
    public async Task ShouldLimitBlockNotificationsGivenTinyWorkerAdmission()
    {
        // Arrange
        const int concurrency = 2;
        const int targetCount = 5;
        var ct = TestContext.Current.CancellationToken;
        var scope = OperationalScope.Global;
        var clock = new ManualTestClock();
        var kv = new FakeKvClient();
        var store = new FitzOperationalStore(kv, "kv://load-test/portia/checkpoints", [scope], clock);
        var targets = Enumerable.Range(0, targetCount)
            .Select(index => new OperationalTarget($"reactor-{index}", $"stream://load-{index}/events/*", scope))
            .ToArray();
        var states = targets.Select(target => new OperationalProcessorState(target, "reactor", Guid.NewGuid(), 1,
            null, new OperationalProcessingSettings(1, 1, 1, 1, 1), [], new OperationalBlock(Guid.NewGuid(), 1),
            [], [], [], 1, DateTimeOffset.UnixEpoch)).ToArray();

        foreach (var state in states)
            Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));

        var twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new BlockingObserver(concurrency, twoStarted, release);
        await using var services = new ServiceCollection()
            .AddScoped<IOperationalBlockObserver>(_ => observer)
            .BuildServiceProvider();
        var admission = new WorkerAdmission(concurrency, clock);
        using var dispatcher = new FitzBlockNotificationDispatcher(store, new InMemoryLeaseClient(),
            services.GetRequiredService<IServiceScopeFactory>(), [scope], clock, admission: admission);

        // Act
        var dispatches = targets.Select(target => dispatcher.DispatchAsync(target, ct)).ToArray();
        await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        var maximum = observer.MaximumActive;
        release.TrySetResult();
        await Task.WhenAll(dispatches);

        // Assert
        Assert.Equal(concurrency, maximum);
        Assert.Equal(targetCount, observer.Calls);
    }

    /// <summary>Critical memory pressure pauses the index scan as well as callback admission.</summary>
    [Fact]
    public async Task ShouldPauseNotificationDiscoveryGivenCriticalMemoryPressure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var scope = OperationalScope.Global;
        var clock = new ManualTestClock();
        var kv = new FakeKvClient();
        var store = new FitzOperationalStore(kv, "kv://load-pause/portia/checkpoints", [scope], clock);
        var target = new OperationalTarget("reactor", "stream://load-pause/events/*", scope);
        var state = new OperationalProcessorState(target, "reactor", Guid.NewGuid(), 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [], new OperationalBlock(Guid.NewGuid(), 1),
            [], [], [], 1, DateTimeOffset.UnixEpoch);
        Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        var admission = new WorkerAdmission(2, clock);
        admission.ObserveHostPressure(new WorkerHostPressureSample(1, 16 * 1024 * 1024,
            512 * 1024 * 1024, true, false));
        await using var services = new ServiceCollection()
            .AddScoped<IOperationalBlockObserver>(_ => new NoopObserver())
            .BuildServiceProvider();
        using var dispatcher = new FitzBlockNotificationDispatcher(store, new InMemoryLeaseClient(),
            services.GetRequiredService<IServiceScopeFactory>(), [scope], clock, admission: admission);
        var transactionsBeforeStart = kv.Transactions.Count;

        // Act
        await dispatcher.StartAsync(ct);
        await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        var transactionsAfterStart = kv.Transactions.Count;
        await dispatcher.StopAsync(ct);

        // Assert
        Assert.Equal(transactionsBeforeStart, transactionsAfterStart);
    }

    sealed class BlockingObserver(int concurrency, TaskCompletionSource twoStarted, TaskCompletionSource release)
        : IOperationalBlockObserver
    {
        int _active;
        int _maximumActive;
        int _calls;

        internal int MaximumActive => Volatile.Read(ref _maximumActive);
        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask BlockRecordedAsync(OperationalBlockNotice notice, CancellationToken ct) => WaitAsync(ct);

        public ValueTask BlockClearedAsync(
            OperationalBlockNotice notice,
            OperationalBlockClearance clearance,
            CancellationToken ct
        ) => WaitAsync(ct);

        async ValueTask WaitAsync(CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _calls);
            var active = Interlocked.Increment(ref _active);

            while (true)
            {
                var current = Volatile.Read(ref _maximumActive);

                if (active <= current || Interlocked.CompareExchange(ref _maximumActive, active, current) == current)
                    break;
            }

            if (active == concurrency)
                twoStarted.TrySetResult();

            try
            {
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _ = Interlocked.Decrement(ref _active);
            }
        }
    }

    sealed class NoopObserver : IOperationalBlockObserver
    {
        public ValueTask BlockRecordedAsync(OperationalBlockNotice notice, CancellationToken ct) =>
            ValueTask.CompletedTask;

        public ValueTask BlockClearedAsync(
            OperationalBlockNotice notice,
            OperationalBlockClearance clearance,
            CancellationToken ct
        ) => ValueTask.CompletedTask;
    }
}
