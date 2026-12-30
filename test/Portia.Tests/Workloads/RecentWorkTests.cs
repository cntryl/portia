using System.Collections.Concurrent;

namespace Cntryl.Portia;

/// <summary>Starting the processors with new events before the ones that have nothing to do.</summary>
public sealed class RecentWorkTests
{
    const int Idle = 300;

    /// <summary>Look-ahead holds only the newest hints that belong to the shard.</summary>
    [Fact]
    public async Task ShouldKeepBoundedOwnedHintsGivenAHotRealm()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var keys = Enumerable.Range(0, Idle).Select(StartingShard.Processor).ToArray();
        var members = keys.ToHashSet();
        var workloads = keys.Append(StartingShard.Processor(Idle)).Select(identity => new CoordinatedWorkload(identity.Name,
            WorkloadScope.PerTenant, static (_, _) => Task.CompletedTask, Source: EventStreamPattern.ForTenant(identity.Name)));
        var source = new RecentEvents();
        await using var shard = new RecentWork(source, source, new WorkloadStreamIndex(workloads), null).Open(ct);
        shard.Observe(new WorkloadPartition(keys, members.Contains));

        // Act
        foreach (var key in keys)
            await source.CommitAndWaitForReadAsync(key);

        await source.CommitAndWaitForReadAsync(StartingShard.Processor(Idle));
        var hints = new List<WorkloadIdentity>();

        while (shard.TryTake(out var next))
            hints.Add(next);

        // Assert
        Assert.Equal(256, hints.Count);
        Assert.Equal(keys.Reverse().Take(256), hints);
    }

    /// <summary>An event committed while the shard had no owner still puts its processor first.</summary>
    [Fact]
    public async Task ShouldRunProcessorFirstGivenAnEventBeforeTheShardStarted()
    {
        // Arrange
        await using var shard = new StartingShard(Idle);
        var waiting = StartingShard.Processor(Idle - 1);
        shard.Source.Commit(waiting);

        // Act
        var order = await shard.RunUntilEveryProcessorStartsAsync();

        // Assert
        Assert.Equal(waiting, order[0]);
    }

    /// <summary>The newest event wins when several processors have some.</summary>
    [Fact]
    public async Task ShouldRunNewestFirstGivenEventsForSeveralProcessors()
    {
        // Arrange
        await using var shard = new StartingShard(Idle);
        shard.Source.Commit(StartingShard.Processor(250));
        shard.Source.Commit(StartingShard.Processor(200));
        shard.Source.Commit(StartingShard.Processor(299));

        // Act
        var order = await shard.RunUntilEveryProcessorStartsAsync();

        // Assert
        Assert.Equal([StartingShard.Processor(299), StartingShard.Processor(200), StartingShard.Processor(250)], order[..3]);
    }

    /// <summary>A processor that has not started has no subscription, so the shard listens for it.</summary>
    [Fact]
    public async Task ShouldRunProcessorAheadOfIdleOnesGivenAnEventDuringTheScan()
    {
        // Arrange
        await using var shard = new StartingShard(Idle);
        var waiting = StartingShard.Processor(Idle - 1);
        shard.OnPass = async (passes, _) =>
        {
            if (passes == 10)
                await shard.Source.CommitAndWaitForReadAsync(waiting);
        };

        // Act
        var order = await shard.RunUntilEveryProcessorStartsAsync();

        // Assert
        Assert.InRange(order.IndexOf(waiting), 10, 12);
    }

    /// <summary>Busy processors cannot keep idle ones from their first pass, and no first pass repeats.</summary>
    [Fact]
    public async Task ShouldStartEveryProcessorOnceGivenEventsThatKeepArriving()
    {
        // Arrange
        await using var shard = new StartingShard(Idle);
        shard.OnPass = async (passes, _) =>
        {
            shard.Source.Commit(StartingShard.Processor(passes % 5));

            if (passes % 10 == 0)
                await shard.Source.CommitAndWaitForReadAsync(StartingShard.Processor(passes % 5));
        };

        // Act
        var order = await shard.RunUntilEveryProcessorStartsAsync();

        // Assert
        Assert.Equal(Idle, order.Count);
        Assert.Equal(Idle, order.Distinct().Count());
    }

    /// <summary>The order is only a hint. Without it the scan still starts every processor.</summary>
    [Fact]
    public async Task ShouldStartEveryProcessorGivenRecentEventsCannotBeRead()
    {
        // Arrange
        await using var shard = new StartingShard(Idle);
        shard.Source.Failure = new IOException("recent events unavailable");

        // Act
        var order = await shard.RunUntilEveryProcessorStartsAsync();

        // Assert
        Assert.Equal(Idle, order.Distinct().Count());
        Assert.True(shard.Source.Reads > 0);
    }

    /// <summary>One subscription per tenant is enough, and it ends once every processor has its own.</summary>
    [Fact]
    public async Task ShouldSubscribeOncePerTenantUntilTheScanEndsGivenManyProcessors()
    {
        // Arrange
        await using var shard = new StartingShard(Idle, tenants: 3);

        // Act
        _ = await shard.RunUntilEveryProcessorStartsAsync();
        await shard.Source.UntilNoSubscriptionsAsync();

        // Assert
        Assert.Equal(3, shard.Source.HighestSubscriptions);
        Assert.Equal(3, shard.Source.Reads);
    }

    /// <summary>A shard with many tenants must not send every lookup at once while leases are being renewed.</summary>
    [Fact]
    public async Task ShouldLimitConcurrentLookupsGivenManyTenants()
    {
        // Arrange
        await using var shard = new StartingShard(RecentWork.MinimumProcessors, tenants: 50);
        shard.Source.Slow = true;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        shard.OnPass = (_, _) => finished.Task;
        var run = shard.RunUntilEveryProcessorStartsAsync();

        // Act
        await shard.Source.UntilReadsAsync(50);
        finished.SetResult();
        _ = await run;

        // Assert
        Assert.InRange(shard.Source.HighestConcurrency, 2, 8);
    }

    /// <summary>Looking up a tenant costs about one pass, so a tenant with only a few processors is just started.</summary>
    [Theory]
    [InlineData(RecentWork.MinimumProcessors - 1, 0)]
    [InlineData(RecentWork.MinimumProcessors, 1)]
    public async Task ShouldReadRecentEventsGivenEnoughProcessorsToReorder(int processors, int reads)
    {
        // Arrange
        await using var shard = new StartingShard(processors);

        // Act
        _ = await shard.RunUntilEveryProcessorStartsAsync();

        // Assert
        Assert.Equal(reads, shard.Source.Reads);
    }

    /// <summary>A tenant that joins a running shard is looked up without looking up the others again.</summary>
    [Fact]
    public async Task ShouldReadOnlyTheNewTenantGivenATenantJoinsTheShard()
    {
        // Arrange
        await using var shard = new StartingShard(Idle);
        _ = await shard.RunUntilEveryProcessorStartsAsync();
        var joined = new WorkloadIdentity($"processor-{Idle - 1}", new TenantId("tenant-1"));
        shard.Source.Commit(joined);

        // Act
        var order = await shard.AddTenantAsync(joined.Tenant!.Value);

        // Assert
        Assert.Equal(joined, order.First(identity => identity.Tenant == joined.Tenant));
        Assert.Equal(["tenant-0", "tenant-1"], shard.Source.ReadRealms);
    }

    /// <summary>Leaving and rejoining a shard cannot keep old lookups or their event subscriptions alive.</summary>
    [Fact]
    public async Task ShouldReplaceRealmWatchGivenTenantLeavesAndRejoinsDuringScan()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var returning = new TenantId("tenant-0");
        var departing = new TenantId("tenant-1");
        var initial = Partition(returning);
        var changed = Partition(departing);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new RecentEvents
        {
            BeforeDisposal = realm => realm == returning.Value ? release.Task : Task.CompletedTask
        };
        var workloads = initial.Keys.Select(identity => new CoordinatedWorkload(identity.Name, WorkloadScope.PerTenant,
            static (_, _) => Task.CompletedTask, Source: EventStreamPattern.ForTenant(identity.Name)));
        await using var shard = new RecentWork(source, source, new WorkloadStreamIndex(workloads), null).Open(ct);
        source.Commit(StartingShard.Processor(0));
        shard.Observe(initial);

        // Act
        bool staleHint;
        int returningBeforeDisposal;

        try
        {
            shard.Observe(changed);
            staleHint = shard.TryTake(out _);
            shard.Observe(initial);
            returningBeforeDisposal = source.ActiveSubscriptions(returning.Value);
        }
        finally
        {
            release.SetResult();
        }

        var teardown = await Record.ExceptionAsync(async () =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));

            while (source.Reads < 3 || source.ActiveSubscriptions(departing.Value) != 0)
                await Task.Delay(1, deadline.Token);
        });
        var returningAfterDisposal = source.ActiveSubscriptions(returning.Value);

        // Assert
        Assert.False(staleHint);
        Assert.Equal(1, returningBeforeDisposal);
        Assert.Null(teardown);
        Assert.Equal(1, returningAfterDisposal);
        Assert.Equal(["tenant-0", "tenant-1", "tenant-0"], source.ReadRealms);

        static WorkloadPartition Partition(TenantId tenant)
        {
            var keys = Enumerable.Range(0, RecentWork.MinimumProcessors)
                .Select(index => new WorkloadIdentity($"processor-{index}", tenant)).ToArray();
            return new WorkloadPartition(keys, keys.ToHashSet().Contains);
        }
    }

    /// <summary>
    ///     Processors that share a scarce dependency queue up behind each other. The ones with new events go
    ///     first, but events that keep arriving for a few of them must not keep the others waiting for good.
    /// </summary>
    [Fact]
    public async Task ShouldRunIdleProcessorsGivenBusyOnesShareTheirDependency()
    {
        // Arrange
        const int processors = 20;
        const int busy = 3;
        await using var shard = new StartingShard(processors, admission: new WorkerAdmission(2, TimeProvider.System,
            dependencyCapacities: [new WorkerDependencyCapacity(StartingShard.Scarce, 1)]));
        var ran = new ConcurrentDictionary<WorkloadIdentity, int>();
        var total = 0;
        var names = Enumerable.Range(0, processors).Select(StartingShard.Processor).ToArray();
        shard.OnPass = async (_, identity) =>
        {
            _ = ran.AddOrUpdate(identity, 1, static (_, count) => count + 1);
            _ = Interlocked.Increment(ref total);

            // One busy processor runs, the next one waits, and the newest event names the one behind them.
            var current = Array.IndexOf(names, identity);
            await shard.Source.CommitAndWaitForReadAsync(names[(current + 2) % busy]);
        };

        // Act
        _ = await shard.RunUntilEveryProcessorStartsAsync();

        // Hundreds of passes fit in the time one thread can be delayed, so only the clock can tell it from starvation.
        var started = TimeProvider.System.GetTimestamp();

        while (ran.Count < processors && TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(5))
            await Task.Delay(1, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(ran.Count == processors, $"{processors - ran.Count} processors never ran in {total} passes.");
    }

    // One shard with one pass at a time, so the order of first passes is exact.
    sealed class StartingShard : IAsyncDisposable
    {
        readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        readonly ConcurrentQueue<WorkloadIdentity> _firstPasses = new();
        readonly ConcurrentDictionary<WorkloadIdentity, bool> _started = new();
        readonly ShardDispatch _dispatch;
        readonly int _processors;
        volatile WorkloadPartition _membership;
        Task? _run;
        int _passes;

        internal const string Scarce = "scarce";
        readonly WorkerAdmission? _admission;

        internal StartingShard(int processors, int tenants = 1, WorkerAdmission? admission = null)
        {
            _admission = admission;
            _processors = processors;
            _membership = Membership(Enumerable.Range(0, tenants).Select(index => new TenantId($"tenant-{index}")));
            var workloads = Enumerable.Range(0, processors).Select(index => new CoordinatedWorkload($"processor-{index}",
                WorkloadScope.PerTenant, static (_, _) => Task.CompletedTask, Source: EventStreamPattern.ForTenant($"processor-{index}")));
            _dispatch = new ShardDispatch(admission?.Turns ?? new PassGate(1), TimeProvider.System, TimeSpan.FromMilliseconds(5),
                RecentWork.Create(Source, workloads, null));
        }

        internal RecentEvents Source { get; } = new();
        internal Func<int, WorkloadIdentity, Task>? OnPass { get; set; }

        internal static WorkloadIdentity Processor(int index) => new($"processor-{index}", new TenantId("tenant-0"));

        internal async Task<List<WorkloadIdentity>> RunUntilEveryProcessorStartsAsync()
        {
            _run ??= _dispatch.RunAsync(() => _membership, Create, _lifetime.Token);
            var expected = _membership.Keys.Count();

            while (_firstPasses.Count < expected)
            {
                if (_run.IsCompleted)
                    await _run;

                await Task.Delay(1, _lifetime.Token);
            }

            return [.. _firstPasses];
        }

        internal Task<List<WorkloadIdentity>> AddTenantAsync(TenantId tenant)
        {
            _membership = Membership(_membership.Keys.Select(key => key.Tenant!.Value).Distinct().Append(tenant));
            return RunUntilEveryProcessorStartsAsync();
        }

        WorkloadPartition Membership(IEnumerable<TenantId> tenants)
        {
            var keys = tenants.SelectMany(tenant => Enumerable.Range(0, _processors)
                .Select(index => new WorkloadIdentity($"processor-{index}", tenant))).ToArray();
            return new WorkloadPartition(keys, keys.ToHashSet().Contains);
        }

        ShardDispatch.Assignment Create(WorkloadIdentity identity, Action wake, CancellationToken ownership)
        {
            _firstPasses.Enqueue(identity);
            Assert.True(_started.TryAdd(identity, true));
            var turn = _admission is null ? null : new DispatchTurn(_admission, [Scarce]);
            var assignment = new ShardDispatch.Assignment(async (woken, ct) =>
            {
                using var permit = turn is null ? null : await turn.WaitAsync(_admission!.EnterAsync([Scarce], woken, ct));

                if (OnPass is { } pass)
                    await pass(Interlocked.Increment(ref _passes), identity);

                return new ShardDispatch.Schedule(turn is null ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, WakeOnCommit: true);
            }, static _ => ValueTask.CompletedTask);
            return assignment with { Turn = turn };
        }

        public async ValueTask DisposeAsync()
        {
            await _lifetime.CancelAsync();

            if (_run is not null)
                await _run.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            _lifetime.Dispose();
        }
    }

    // Each processor reads the area with its own name, so committing to that area names exactly one.
    sealed class RecentEvents : IDomainEventNotifier, IRecentStreamSource
    {
        readonly Lock _gate = new();
        readonly List<EventStreamAddress> _events = [];
        readonly List<Subscription> _subscriptions = [];
        readonly List<string> _readRealms = [];

        int _concurrent;

        internal Exception? Failure { get; set; }
        internal bool Slow { get; set; }
        internal Func<string, Task>? BeforeDisposal { get; init; }
        internal int HighestConcurrency { get; private set; }
        internal int HighestSubscriptions { get; private set; }
        internal int Reads => ReadRealms.Length;

        internal int ActiveSubscriptions(string realm)
        {
            lock (_gate)
                return _subscriptions.Count(item => item.Realm == realm);
        }

        internal string[] ReadRealms
        {
            get
            {
                lock (_gate)
                    return [.. _readRealms];
            }
        }

        internal void Commit(WorkloadIdentity identity)
        {
            Subscription[] subscriptions;

            lock (_gate)
            {
                _events.Add(new EventStreamAddress(identity.Tenant!.Value.Value, identity.Name, "one"));
                subscriptions = [.. _subscriptions.Where(item => item.Realm == identity.Tenant.Value.Value)];
            }

            foreach (var subscription in subscriptions)
                subscription.Signal();
        }

        // Once the watch waits again, it has reported everything it read.
        internal async Task CommitAndWaitForReadAsync(WorkloadIdentity identity)
        {
            Task[] idle;

            lock (_gate)
                idle = [.. _subscriptions.Select(item => item.NextWaitAsync())];

            Commit(identity);
            await Task.WhenAll(idle).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        internal async Task UntilReadsAsync(int count)
        {
            while (Reads < count)
                await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        internal async Task UntilNoSubscriptionsAsync()
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_subscriptions.Count == 0)
                        return;
                }

                await Task.Delay(1, TestContext.Current.CancellationToken);
            }
        }

        async ValueTask RequestAsync(CancellationToken ct)
        {
            if (!Slow)
                return;

            lock (_gate)
                HighestConcurrency = Math.Max(HighestConcurrency, ++_concurrent);

            await Task.Delay(2, ct);

            lock (_gate)
                _concurrent--;
        }

        public async ValueTask<IDomainEventSubscription> SubscribeAsync(EventStreamPattern pattern, CancellationToken ct = default)
        {
            await RequestAsync(ct);

            lock (_gate)
            {
                var subscription = new Subscription(this, pattern.Realm);
                _subscriptions.Add(subscription);
                HighestSubscriptions = Math.Max(HighestSubscriptions, _subscriptions.Count);
                return subscription;
            }
        }

        public async ValueTask<RecentStreams> ReadRecentStreamsAsync(string realm, ulong after, int limit, CancellationToken ct)
        {
            await RequestAsync(ct);

            lock (_gate)
            {
                _readRealms.Add(realm);

                if (Failure is not null)
                    throw Failure;

                var streams = _events.Select((stream, index) => new RecentStream(stream, (ulong)index + 1))
                    .Skip((int)after).Where(item => item.Stream.Realm == realm).Reverse().Take(limit).ToArray();
                return new RecentStreams(streams, (ulong)_events.Count);
            }
        }

        sealed class Subscription(RecentEvents owner, string realm) : IDomainEventSubscription
        {
            readonly SemaphoreSlim _signals = new(0);
            TaskCompletionSource? _waiting;

            internal string Realm => realm;
            internal void Signal() => _ = _signals.Release();
            internal Task NextWaitAsync() => (_waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

            public async ValueTask WaitAsync(CancellationToken ct = default)
            {
                if (_signals.CurrentCount == 0)
                    _ = Interlocked.Exchange(ref _waiting, null)?.TrySetResult();

                await _signals.WaitAsync(ct);
            }

            public async ValueTask DisposeAsync()
            {
                if (owner.BeforeDisposal is { } beforeDisposal)
                    await beforeDisposal(Realm);

                lock (owner._gate)
                    _ = owner._subscriptions.Remove(this);

                _ = Interlocked.Exchange(ref _waiting, null)?.TrySetResult();
            }
        }
    }
}
