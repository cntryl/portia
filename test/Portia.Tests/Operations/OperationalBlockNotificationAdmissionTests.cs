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

    /// <summary>A failed page read preserves progress so the next poll reaches later targets.</summary>
    [Fact]
    public async Task ShouldResumeTargetDiscoveryGivenPageReadFailsAfterProgress()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var scope = OperationalScope.Global;
        var clock = new ManualTestClock();
        var kv = new FakeKvClient();
        var store = new FitzOperationalStore(kv, "kv://page-retry/portia/checkpoints", [scope], clock);

        foreach (var index in Enumerable.Range(0, 32))
        {
            var target = new OperationalTarget($"reactor-{index}", "stream://page-retry/events/*", scope);
            var state = new OperationalProcessorState(target, "reactor", Guid.NewGuid(), 1, null,
                new OperationalProcessingSettings(1, 1, 1, 1, 1), [], new OperationalBlock(Guid.NewGuid(), 1),
                [], [], [], 1, DateTimeOffset.UnixEpoch);
            Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        }

        var observed = new List<OperationalTarget>();
        await using var services = new ServiceCollection()
            .AddScoped<IOperationalBlockObserver>(_ => new RecordingObserver(observed))
            .BuildServiceProvider();
        using var dispatcher = new FitzBlockNotificationDispatcher(store, new InMemoryLeaseClient(),
            services.GetRequiredService<IServiceScopeFactory>(), [scope], clock,
            admission: new WorkerAdmission(1, clock));
        var reads = 0;
        kv.OnGet = () =>
        {
            _ = Interlocked.Increment(ref reads);
            return null;
        };
        await dispatcher.StartAsync(ct);
        var poll = await clock.WaitForDelayAsync(ct);
        var openingReads = Volatile.Read(ref reads);

        // Act
        try
        {
            kv.BeginFailure = new IOException("discovery temporarily unavailable");
            clock.Advance(poll);
            poll = await clock.WaitForDelayAsync(ct);
            kv.BeginFailure = null;
            clock.Advance(poll);
            _ = await clock.WaitForDelayAsync(ct);
        }
        finally
        {
            await dispatcher.StopAsync(ct);
        }

        // Assert
        Assert.Multiple(
            () => Assert.Equal(2, observed.Distinct().Count()),
            () => Assert.InRange(openingReads, 1, 16));
    }

    /// <summary>Discovery reports a damaged index without ending the dispatcher lifetime.</summary>
    [Fact]
    public async Task ShouldKeepPollingGivenTargetIndexEndsBeforeDeclaredCount()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var scope = OperationalScope.Global;
        var clock = new ManualTestClock();
        var kv = new FakeKvClient();
        var store = new FitzOperationalStore(kv, "kv://page-count/portia/checkpoints", [scope], clock);

        foreach (var name in new[] { "first", "second" })
        {
            var target = new OperationalTarget(name, "stream://page-count/events/*", scope);
            var state = new OperationalProcessorState(target, "reactor", Guid.NewGuid(), 1, null,
                new OperationalProcessingSettings(1, 1, 1, 1, 1), [], null, [], [], [], 0, DateTimeOffset.UnixEpoch);
            Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        }

        var indexKey = System.Text.Encoding.UTF8.GetBytes("operations-index-v1\0global");

        await using (var tx = await kv.BeginAsync("kv://page-count/portia/index", KvMode.ReadWrite, ct))
        {
            var facts = new FitzOperationalFacts(tx, indexKey, FitzLimits.MaxFrameSize);
            await facts.WriteHeadAsync(ReadOnlyMemory<byte>.Empty, 3, ct);
            await tx.CommitAsync(KvDurability.Buffered, ct);
        }

        await using var services = new ServiceCollection().BuildServiceProvider();
        var logger = new CapturingLogger<FitzBlockNotificationDispatcher>();
        using var dispatcher = new FitzBlockNotificationDispatcher(store, new InMemoryLeaseClient(),
            services.GetRequiredService<IServiceScopeFactory>(), [scope], clock, logger: logger,
            admission: new WorkerAdmission(1, clock));
        await dispatcher.StartAsync(ct);
        var poll = await clock.WaitForDelayAsync(ct);

        // Act
        clock.Advance(poll);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var nextPoll = clock.WaitForDelayAsync(waiting.Token);
        var completed = await Task.WhenAny(nextPoll, dispatcher.ExecuteTask!);
        await waiting.CancelAsync();
        await dispatcher.StopAsync(ct);

        // Assert
        Assert.Same(nextPoll, completed);
        Assert.True(nextPoll.IsCompletedSuccessfully);
        Assert.Contains("2 of 3 indexed targets", Assert.Single(logger.Entries).Message, StringComparison.Ordinal);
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

    sealed class RecordingObserver(List<OperationalTarget> observed) : IOperationalBlockObserver
    {
        public ValueTask BlockRecordedAsync(OperationalBlockNotice notice, CancellationToken ct)
        {
            observed.Add(notice.Target);
            return ValueTask.CompletedTask;
        }

        public ValueTask BlockClearedAsync(
            OperationalBlockNotice notice,
            OperationalBlockClearance clearance,
            CancellationToken ct
        ) => ValueTask.CompletedTask;
    }
}
