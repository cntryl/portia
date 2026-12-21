using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Cntryl.Portia;

/// <summary>
///     Verifies the tenant control plane end to end: <see cref="EventSourcedTenantDirectory{TStart,TStop}" />
///     reading real tenant lifecycle events off a real <see cref="InMemoryEventStore" />, driving a
///     real <see cref="MultiTenantRunner" /> — not mocked at either layer — so tenants discovered at
///     startup and tenants added or removed live both actually start and stop the right per-tenant
///     work.
/// </summary>
public sealed class MultiTenancyTests
{
    static readonly EventStreamPattern TenantRegistryPattern =
        EventStreamPattern.ForPattern("global", "tenants", "registry");

    static readonly EventStreamAddress RegistryStream = new("global", "tenants", "registry");

    static readonly TenantId[] StaggeredRestartTenants =
    [
        new("acme"), new("globex"), new("initech"), new("umbrella"),
        new("soylent"), new("wonka"), new("stark"), new("wayne")
    ];

    /// <summary>A new directory resumes after the persisted cursor and still applies later removals.</summary>
    [Fact]
    public async Task ShouldResumeTenantMembershipGivenDurableSnapshot()
    {
        // Arrange
        var events = new InMemoryEventStore();
        await RegisterTenantAsync(events, "acme");
        await RegisterTenantAsync(events, "beta");
        var snapshots = new FitzKvTenantDirectorySnapshotStore(new FakeKvClient(), "kv://global/tenants/snapshots");
        var firstReader = new CountingEventReader(events);

        // Act
        var first = TenantDirectorySnapshots.Create<TenantRegistered, TenantDeregistered>(firstReader,
            TenantRegistryPattern, GetTenantId, snapshots);

        // Assert
        Assert.Equal(2, (await ReadActiveTenantsAsync(first)).Count);
        Assert.Equal(EventCursor.Start, firstReader.Cursors.Single());

        await DeregisterTenantAsync(events, "acme");
        var restartedReader = new CountingEventReader(events);
        var restarted = TenantDirectorySnapshots.Create<TenantRegistered, TenantDeregistered>(restartedReader,
            TenantRegistryPattern, GetTenantId, snapshots);
        Assert.Equal([new TenantId("beta")], await ReadActiveTenantsAsync(restarted));
        Assert.NotEqual(EventCursor.Start, restartedReader.Cursors.Single());

        var thirdReader = new CountingEventReader(events);
        var third = TenantDirectorySnapshots.Create<TenantRegistered, TenantDeregistered>(thirdReader,
            TenantRegistryPattern, GetTenantId, snapshots);
        Assert.Equal([new TenantId("beta")], await ReadActiveTenantsAsync(third));
        Assert.Equal((await snapshots.LoadAsync(TenantRegistryPattern, TestContext.Current.CancellationToken))!.Cursor, thirdReader.Cursors.Single());
    }

    /// <summary>A worker cursor starts from the persisted roster before reading later changes.</summary>
    [Fact]
    public async Task ShouldResumeWorkerCursorGivenDurableSnapshot()
    {
        // Arrange
        var events = new InMemoryEventStore();
        await RegisterTenantAsync(events, "acme");
        var snapshots = new FitzKvTenantDirectorySnapshotStore(new FakeKvClient(), "kv://global/tenants/snapshots");

        // Act
        var first = TenantDirectorySnapshots.Create<TenantRegistered, TenantDeregistered>(events,
            TenantRegistryPattern, GetTenantId, snapshots);

        // Assert
        await using (var cursor = await first.OpenCursorAsync(TestContext.Current.CancellationToken))
        {
            Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("acme")),
                await ReadOneAsync(cursor));
        }

        var resumedReader = new CountingEventReader(events);
        var resumed = TenantDirectorySnapshots.Create<TenantRegistered, TenantDeregistered>(resumedReader,
            TenantRegistryPattern, GetTenantId, snapshots);
        await using (var cursor = await resumed.OpenCursorAsync(TestContext.Current.CancellationToken))
        {
            Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("acme")),
                await ReadOneAsync(cursor));
        }

        Assert.NotEqual(EventCursor.Start, resumedReader.Cursors.Single());
    }

    /// <summary>One live change catches up on restart without rewriting the full roster.</summary>
    [Fact]
    public async Task ShouldBatchRosterWritesAndReplayUnsavedTailGivenLiveRosterChanges()
    {
        // Arrange
        var events = new InMemoryEventStore();
        await RegisterTenantAsync(events, "acme");
        var snapshots = new FitzKvTenantDirectorySnapshotStore(new FakeKvClient(), "kv://global/tenants/snapshots");
        var directory = TenantDirectorySnapshots.Create<TenantRegistered, TenantDeregistered>(events,
            TenantRegistryPattern, GetTenantId, snapshots);
        await using var cursor = await directory.OpenCursorAsync(TestContext.Current.CancellationToken);
        _ = await ReadOneAsync(cursor);
        var persisted = (await snapshots.LoadAsync(TenantRegistryPattern, TestContext.Current.CancellationToken))!.Cursor;

        // Act
        await RegisterTenantAsync(events, "beta");

        // Assert
        Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("beta")),
            await ReadOneAsync(cursor));
        Assert.Equal(persisted, (await snapshots.LoadAsync(TenantRegistryPattern, TestContext.Current.CancellationToken))!.Cursor);

        var restarted = TenantDirectorySnapshots.Create<TenantRegistered, TenantDeregistered>(events,
            TenantRegistryPattern, GetTenantId, snapshots);
        Assert.Equal([new TenantId("acme"), new TenantId("beta")],
            (await ReadActiveTenantsAsync(restarted)).OrderBy(tenant => tenant.Value, StringComparer.Ordinal));
    }

    // AppendAsync is optimistic-concurrency versioned per aggregate stream, and every test in
    // this file appends to the same fixed registry stream address — each test tracks its own
    // running version here rather than assuming a fixed 0/1, since tests appending more than one
    // event (or more than one tenant) would otherwise collide on a hardcoded expected version.
    readonly ConditionalWeakTable<InMemoryEventStore, StrongBox<ulong>> _registryVersions = [];

    /// <summary>
    ///     Verifies that a tenant already registered before the runner starts is picked up at
    ///     startup — not missed because it predates the run.
    /// </summary>
    [Fact]
    public async Task ShouldStartTenantGivenTenantRegisteredBeforeStartup()
    {
        // Arrange
        var store = new InMemoryEventStore();
        await RegisterTenantAsync(store, "acme");
        var directory = CreateDirectory(store);
        var runner = new MultiTenantRunner(directory);
        var started = new ConcurrentBag<TenantId>();
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(
            async (tenantId, ct) =>
            {
                started.Add(tenantId);
                await WaitForCancellationAsync(ct);
            },
            (_, _) => Task.CompletedTask,
            cts.Token);

        await WaitUntilAsync(() => started.Contains(new TenantId("acme")));
        cts.Cancel();

        // Act
        await AwaitRunAsync(run);

        // Assert
        Assert.Contains(new TenantId("acme"), started);
    }

    /// <summary>
    ///     Verifies that a tenant registered after the runner has already started is picked up live,
    ///     through <see cref="ITenantDirectory.WatchAsync" />.
    /// </summary>
    [Fact]
    public async Task ShouldStartTenantGivenTenantRegisteredWhileRunning()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var directory = CreateDirectory(store);
        var runner = new MultiTenantRunner(directory);
        var started = new ConcurrentBag<TenantId>();
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(
            async (tenantId, ct) =>
            {
                started.Add(tenantId);
                await WaitForCancellationAsync(ct);
            },
            (_, _) => Task.CompletedTask,
            cts.Token);

        await RegisterTenantAsync(store, "globex");

        await WaitUntilAsync(() => started.Contains(new TenantId("globex")));
        cts.Cancel();

        // Act
        await AwaitRunAsync(run);

        // Assert
        Assert.Contains(new TenantId("globex"), started);
    }

    /// <summary>
    ///     Verifies that removing a tenant cancels its running work and calls the stop callback —
    ///     the per-tenant instance actually stops, not just gets forgotten.
    /// </summary>
    [Fact]
    public async Task ShouldStopTenantGivenRunningTenantWhenDeregistered()
    {
        // Arrange
        var store = new InMemoryEventStore();
        await RegisterTenantAsync(store, "initech");
        var directory = CreateDirectory(store);
        var runner = new MultiTenantRunner(directory);
        var started = new ConcurrentBag<TenantId>();
        var stopped = new ConcurrentBag<TenantId>();
        var observedCancellation = new TaskCompletionSource();
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(
            async (tenantId, ct) =>
            {
                started.Add(tenantId);

                try
                {
                    await WaitForCancellationAsync(ct);
                }
                finally
                {
                    _ = observedCancellation.TrySetResult();
                }
            },
            (tenantId, _) =>
            {
                stopped.Add(tenantId);
                return Task.CompletedTask;
            },
            cts.Token);

        await WaitUntilAsync(() => started.Contains(new TenantId("initech")));
        await DeregisterTenantAsync(store, "initech");

        await WaitUntilAsync(() => stopped.Contains(new TenantId("initech")));
        await observedCancellation.Task;

        cts.Cancel();

        // Act
        await AwaitRunAsync(run);

        // Assert
        Assert.Contains(new TenantId("initech"), stopped);
    }

    /// <summary>
    ///     Verifies that cancelling the whole run stops every still-active tenant, calling the stop
    ///     callback for each.
    /// </summary>
    [Fact]
    public async Task ShouldStopEveryActiveTenantGivenRunningTenantsWhenRunCancelled()
    {
        // Arrange
        var store = new InMemoryEventStore();
        await RegisterTenantAsync(store, "a");
        await RegisterTenantAsync(store, "b");
        var directory = CreateDirectory(store);
        var runner = new MultiTenantRunner(directory);
        var started = new ConcurrentBag<TenantId>();
        var stopped = new ConcurrentBag<TenantId>();
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(
            async (tenantId, ct) =>
            {
                started.Add(tenantId);
                await WaitForCancellationAsync(ct);
            },
            (tenantId, _) =>
            {
                stopped.Add(tenantId);
                return Task.CompletedTask;
            },
            cts.Token);

        await WaitUntilAsync(() => started.Count == 2);
        cts.Cancel();

        // Act
        await AwaitRunAsync(run);

        // Assert
        Assert.Contains(new TenantId("a"), stopped);
        Assert.Contains(new TenantId("b"), stopped);
    }

    /// <summary>Shutdown does not wait forever for an application stop callback that ignores cancellation.</summary>
    [Fact]
    public async Task ShouldBoundStopCallbackGivenShutdownToken()
    {
        // Arrange
        var store = new InMemoryEventStore();
        await RegisterTenantAsync(store, "blocked");
        var runner = new MultiTenantRunner(CreateDirectory(store),
            new MultiTenantRunnerOptions { ShutdownGrace = TimeSpan.FromMilliseconds(50) });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(
            async (tenantId, ct) =>
            {
                _ = tenantId;
                _ = started.TrySetResult();
                await WaitForCancellationAsync(ct);
            },
            async (tenantId, stopToken) =>
            {
                _ = tenantId;
                _ = stopToken;
                _ = stopEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
            },
            cts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cts.Cancel();

        // Act
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(stopEntered.Task.IsCompleted);
    }

    /// <summary>Shutdown gives cooperative application cleanup a real bounded grace interval.</summary>
    [Fact]
    public async Task ShouldAllowStopCallbackToCompleteGivenShutdownGrace()
    {
        // Arrange
        var store = new InMemoryEventStore();
        await RegisterTenantAsync(store, "cooperative");
        var runner = new MultiTenantRunner(CreateDirectory(store),
            new MultiTenantRunnerOptions { ShutdownGrace = TimeSpan.FromSeconds(1) });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCompleted = false;
        using var cts = new CancellationTokenSource();
        var run = runner.RunAsync(
            async (tenantId, ct) =>
            {
                _ = tenantId;
                _ = started.TrySetResult();
                await WaitForCancellationAsync(ct);
            },
            async (tenantId, stopToken) =>
            {
                _ = tenantId;
                await Task.Delay(TimeSpan.FromMilliseconds(50), stopToken);
                cleanupCompleted = true;
            },
            cts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cts.Cancel();

        // Act
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(cleanupCompleted);
    }

    /// <summary>
    ///     Verifies that every active-tenant read is a complete current snapshot, even though the
    ///     event-sourced directory advances an internal stream offset between reads. Reconnect
    ///     reconciliation depends on unchanged tenants remaining present while newly removed tenants
    ///     disappear.
    /// </summary>
    [Fact]
    public async Task ShouldReturnCompleteActiveSnapshotGivenRepeatedReads()
    {
        // Arrange
        var store = new InMemoryEventStore();
        await RegisterTenantAsync(store, "acme");
        var directory = CreateDirectory(store);

        var first = await ReadActiveTenantsAsync(directory);
        var unchanged = await ReadActiveTenantsAsync(directory);
        await RegisterTenantAsync(store, "globex");
        var added = await ReadActiveTenantsAsync(directory);
        await DeregisterTenantAsync(store, "acme");

        // Act
        var removed = await ReadActiveTenantsAsync(directory);

        // Assert
        Assert.Equal([new TenantId("acme")], first);
        Assert.Equal([new TenantId("acme")], unchanged);
        Assert.Equal(2, added.Count);
        Assert.Contains(new TenantId("acme"), added);
        Assert.Contains(new TenantId("globex"), added);
        Assert.Equal([new TenantId("globex")], removed);
    }

    /// <summary>
    ///     Verifies that a transient failure from the tenant directory's live watch stream — a
    ///     network blip in a real implementation — doesn't permanently kill tenant management for
    ///     the rest of the process. <see cref="MultiTenantRunner" /> must reconnect and keep
    ///     discovering tenant changes, the same resilience <see cref="QueueRunner" /> and
    ///     <see cref="RequestNotificationRunner" /> already has for its own notification stream.
    /// </summary>
    [Fact]
    public async Task ShouldReconnectGivenTenantDirectoryWatchStreamFault()
    {
        // Arrange
        var directory = new FlakyWatchTenantDirectory();
        var runner = new MultiTenantRunner(directory);
        var started = new ConcurrentBag<TenantId>();
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(
            (tenantId, ct) =>
            {
                started.Add(tenantId);
                return WaitForCancellationAsync(ct);
            },
            (_, _) => Task.CompletedTask,
            cts.Token);

        // Act
        // The first watch stream throws as soon as it's subscribed to; a working runner
        // reconnects and picks up the tenant that arrives on the *second* attempt.
        var exception = await Record.ExceptionAsync(async () =>
        {
            await WaitUntilAsync(() => started.Contains(new TenantId("recovered-after-reconnect")));
            cts.Cancel();
            await AwaitRunAsync(run);
        });

        // Assert
        Assert.Null(exception);
        Assert.Contains(new TenantId("recovered-after-reconnect"), started);
    }

    /// <summary>
    ///     Regression test for a stateful directory (like <see cref="EventSourcedTenantDirectory{TStart,TStop}" />)
    ///     whose <c>GetActiveTenantsAsync</c> resumes from its own internal offset rather than a
    ///     fresh read: a tenant deregistered during a watch-stream outage never appears as its own
    ///     "Removed" change (the offset already moved past it) — it's simply absent from the next
    ///     snapshot. A runner that only starts what a reconnect snapshot yields, without reconciling
    ///     against what it's still tracking as active, orphans that tenant forever: it keeps running,
    ///     with no future change left to ever stop it.
    /// </summary>
    [Fact]
    public async Task ShouldStopTenantGivenSnapshotOmittingTenantAfterWatchStreamOutage()
    {
        // Arrange
        var directory = new OutageDuringWhichTenantWasRemovedDirectory();
        var runner = new MultiTenantRunner(directory);
        var started = new ConcurrentBag<TenantId>();
        var stopped = new ConcurrentBag<TenantId>();
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(
            (tenantId, ct) =>
            {
                started.Add(tenantId);
                return WaitForCancellationAsync(ct);
            },
            (tenantId, _) =>
            {
                stopped.Add(tenantId);
                return Task.CompletedTask;
            },
            cts.Token);

        // "acme" starts at startup, the watch stream then fails, and the reconnect snapshot no
        // longer reports "acme" at all (simulating it being deregistered during the outage and
        // folded into the directory's own offset advance) — a correct runner stops it.
        await WaitUntilAsync(() => stopped.Contains(new TenantId("acme")));

        cts.Cancel();

        // Act
        await AwaitRunAsync(run);

        // Assert
        Assert.Contains(new TenantId("acme"), started);
        Assert.Contains(new TenantId("acme"), stopped);
    }

    /// <summary>The membership observer reconciles a tenant omitted by a reconnect snapshot.</summary>
    [Fact]
    public async Task ShouldStopMembershipGivenSnapshotOmittingTenantAfterWatchStreamOutage()
    {
        // Arrange
        var directory = new OutageDuringWhichTenantWasRemovedDirectory();
        var runner = new MultiTenantRunner(directory);
        var acme = new TenantId("acme");
        var started = new ConcurrentBag<TenantId>();
        var stopped = new ConcurrentBag<TenantId>();
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunMembershipAsync(started.Add, stopped.Add, cancellation.Token);

        // Act
        await WaitUntilAsync(() => stopped.Contains(acme));
        cancellation.Cancel();
        await AwaitRunAsync(run);

        // Assert
        Assert.Contains(acme, started);
        Assert.Contains(acme, stopped);
    }

    /// <summary>
    ///     Verifies that a watch stream which keeps completing cleanly (never throwing, never
    ///     blocking) — an unusual but real possibility — still gets the same one-second backoff
    ///     between reconnect attempts as a genuinely faulting one, rather than spinning as fast as
    ///     the directory allows.
    /// </summary>
    [Fact]
    public async Task ShouldBackOffGivenWatchStreamCompletingCleanlyWithoutThrowing()
    {
        // Arrange
        var directory = new CleanlyCompletingWatchDirectory();
        var clock = new WaitingClock();
        var runner = new MultiTenantRunner(directory, timeProvider: clock);
        using var cts = new CancellationTokenSource();

        // Act
        var run = runner.RunAsync(
            (_, ct) => WaitForCancellationAsync(ct),
            (_, _) => Task.CompletedTask,
            cts.Token);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.Scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        cts.Cancel();
        await AwaitRunAsync(run);
        Assert.Equal(1, directory.WatchAttempts);
    }

    /// <summary>Failed tenant workloads retry at different times instead of stampeding together.</summary>
    [Fact]
    public async Task ShouldStaggerTenantRestartsGivenSimultaneousWorkloadFailures()
    {
        // Arrange
        var tenants = StaggeredRestartTenants;
        var directory = new FixedTenantDirectory(tenants);
        var clock = new ManualTestClock();
        var runner = new MultiTenantRunner(directory, timeProvider: clock);
        var attempts = new ConcurrentDictionary<TenantId, int>();
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunAsync((tenant, token) =>
        {
            if (attempts.AddOrUpdate(tenant, 1, static (_, current) => current + 1) == 1)
                return Task.FromException(new IOException("Initial tenant workload failure."));

            return WaitForCancellationAsync(token);
        }, (_, _) => Task.CompletedTask, cancellation.Token);

        // Act
        var retryDelays = new List<TimeSpan>();

        try
        {
            await WaitUntilAsync(() => attempts.Count == tenants.Length);

            for (var i = 0; i < tenants.Length; i++)
                retryDelays.Add(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            await cancellation.CancelAsync();
            await AwaitRunAsync(run);
        }

        // Assert
        Assert.All(retryDelays, delay => Assert.InRange(delay, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5)));
        Assert.True(retryDelays.Max() - retryDelays.Min() > TimeSpan.FromMilliseconds(100),
            $"Expected tenant retry times to be spread out, got: {string.Join(", ", retryDelays)}.");
    }

    /// <summary>Repeated tenant workload failures increase that tenant's restart delay.</summary>
    [Fact]
    public async Task ShouldIncreaseTenantRestartBackoffGivenRepeatedWorkloadFailures()
    {
        // Arrange
        var clock = new ManualTestClock();
        var runner = new MultiTenantRunner(new FixedTenantDirectory(new TenantId("acme")), timeProvider: clock);
        var attempts = 0;
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunAsync((_, _) =>
        {
            _ = Interlocked.Increment(ref attempts);
            return Task.FromException(new IOException("Persistent tenant workload failure."));
        }, (_, _) => Task.CompletedTask, cancellation.Token);
        var retryDelays = new List<TimeSpan>();

        // Act
        try
        {
            for (var attempt = 1; attempt <= 6; attempt++)
            {
                await WaitUntilAsync(() => Volatile.Read(ref attempts) >= attempt);
                retryDelays.Add(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));

                if (attempt < 6)
                    clock.Advance(retryDelays[^1]);
            }
        }
        finally
        {
            await cancellation.CancelAsync();
            await AwaitRunAsync(run);
        }

        // Assert
        Assert.True(retryDelays[1] > retryDelays[0],
            $"Expected repeated failures to back off, got {string.Join(" then ", retryDelays)}.");
        Assert.InRange(retryDelays[0], TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5));
        Assert.InRange(retryDelays[1], TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(30), retryDelays[^1]);
    }

    /// <summary>The same tenant's restart phase differs across runner instances.</summary>
    [Fact]
    public async Task ShouldDesynchronizeTenantRestartsAcrossRunnerInstancesGivenSameTenantFailure()
    {
        // Arrange
        var tenant = new TenantId("acme");
        var firstClock = new ManualTestClock();
        var secondClock = new ManualTestClock();
        var firstRunner = new MultiTenantRunner(new FixedTenantDirectory(tenant), 0, timeProvider: firstClock);
        var secondRunner = new MultiTenantRunner(new FixedTenantDirectory(tenant), uint.MaxValue, timeProvider: secondClock);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        var firstRun = firstRunner.RunAsync((_, _) =>
            Task.FromException(new IOException("Tenant workload unavailable.")),
            (_, _) => Task.CompletedTask, firstCancellation.Token);
        var secondRun = secondRunner.RunAsync((_, _) =>
            Task.FromException(new IOException("Tenant workload unavailable.")),
            (_, _) => Task.CompletedTask, secondCancellation.Token);
        TimeSpan firstDelay = default;
        TimeSpan secondDelay = default;

        // Act
        try
        {
            firstDelay = await firstClock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            secondDelay = await secondClock.WaitForDelayAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            await firstCancellation.CancelAsync();
            await secondCancellation.CancelAsync();
            await Task.WhenAll(AwaitRunAsync(firstRun), AwaitRunAsync(secondRun));
        }

        // Assert
        Assert.NotEqual(firstDelay, secondDelay);
    }

    /// <summary>A large membership starts tenant callbacks within the configured synchronous-start limit.</summary>
    [Fact]
    public async Task ShouldLimitConcurrentTenantStartsGivenLargeInitialMembership()
    {
        // Arrange
        var tenants = Enumerable.Range(0, 64).Select(index => new TenantId($"tenant-{index}")).ToArray();
        var directory = new StartTrackingTenantDirectory(tenants);
        var runner = new MultiTenantRunner(directory, new MultiTenantRunnerOptions { MaximumConcurrentStarts = 2 });
        var entered = 0;
        var twoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exceededLimit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseStarts = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunAsync((tenant, ct) =>
        {
            _ = tenant;
            var count = Interlocked.Increment(ref entered);

            if (count == 2)
                _ = twoEntered.TrySetResult();
            else if (count > 2)
                _ = exceededLimit.TrySetResult();

            if (count == tenants.Length)
                _ = allEntered.TrySetResult();

            releaseStarts.Wait(ct);
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, (_, _) => Task.CompletedTask, cancellation.Token);
        var exceededBeforeRelease = false;

        // Act
        try
        {
            await Task.WhenAll(twoEntered.Task, directory.WatchStarted.Task)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            exceededBeforeRelease = await Task.WhenAny(exceededLimit.Task,
                    Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken)) == exceededLimit.Task;
            releaseStarts.Set();
            await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            releaseStarts.Set();
            await cancellation.CancelAsync();
            await AwaitRunAsync(run);
        }

        // Assert
        Assert.False(exceededBeforeRelease);
        Assert.Equal(tenants.Length, entered);
    }

    /// <summary>Membership observation tracks a large snapshot without tenant execution lifetimes.</summary>
    [Fact]
    public async Task ShouldObserveLargeTenantMembershipGivenSynchronousUpdates()
    {
        // Arrange
        var tenants = Enumerable.Range(0, 64).Select(index => new TenantId($"tenant-{index}")).ToArray();
        var directory = new StartTrackingTenantDirectory(tenants);
        var runner = new MultiTenantRunner(directory);
        var started = new ConcurrentDictionary<TenantId, int>();
        var stopped = new ConcurrentDictionary<TenantId, int>();
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunMembershipAsync(tenant => started.AddOrUpdate(tenant, 1, static (_, count) => count + 1),
            tenant => stopped.AddOrUpdate(tenant, 1, static (_, count) => count + 1), cancellation.Token);
        bool observedBeforeWatch;

        // Act
        try
        {
            await directory.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            observedBeforeWatch = started.Count == tenants.Length;
            await cancellation.CancelAsync();
            await AwaitRunAsync(run);
        }
        finally
        {
            await cancellation.CancelAsync();
            await AwaitRunAsync(run);
        }

        // Assert
        Assert.True(observedBeforeWatch);
        Assert.Equal(tenants.Length, started.Count);
        Assert.Equal(tenants.Length, stopped.Count);
        Assert.All(started.Values, count => Assert.Equal(1, count));
        Assert.All(stopped.Values, count => Assert.Equal(1, count));
    }

    /// <summary>Resumable changes apply once, and shutdown stops the remaining active membership.</summary>
    [Fact]
    public async Task ShouldApplyResumableMembershipChangesGivenDuplicateNotifications()
    {
        // Arrange
        var directory = new MembershipChangeDirectory();
        var runner = new MultiTenantRunner(directory);
        var started = new ConcurrentDictionary<TenantId, int>();
        var stopped = new ConcurrentDictionary<TenantId, int>();
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunMembershipAsync(tenant => started.AddOrUpdate(tenant, 1, static (_, count) => count + 1),
            tenant => stopped.AddOrUpdate(tenant, 1, static (_, count) => count + 1), cancellation.Token);

        // Act
        await directory.ChangesDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await AwaitRunAsync(run);

        // Assert
        Assert.Equal(2, started.Count);
        Assert.Equal(2, stopped.Count);
        Assert.Equal(1, started[new TenantId("alpha")]);
        Assert.Equal(1, started[new TenantId("beta")]);
        Assert.Equal(1, stopped[new TenantId("alpha")]);
        Assert.Equal(1, stopped[new TenantId("beta")]);
    }

    /// <summary>A synchronous cursor burst stops applying tenant changes once the host cancels.</summary>
    [Fact]
    public async Task ShouldStopApplyingMembershipGivenCancellationDuringSynchronousCursorBurst()
    {
        // Arrange
        var directory = new MembershipChangeDirectory();
        var runner = new MultiTenantRunner(directory);
        var started = new List<TenantId>();
        var stopped = new List<TenantId>();
        using var cancellation = new CancellationTokenSource();

        // Act
        await runner.RunMembershipAsync(tenant =>
        {
            started.Add(tenant);
            cancellation.Cancel();
        }, stopped.Add, cancellation.Token);

        // Assert
        Assert.Equal([new TenantId("alpha")], started);
        Assert.Equal(started, stopped);
        Assert.False(directory.ChangesDelivered.Task.IsCompleted);
    }

    /// <summary>A consumed cursor event remains pending when its membership callback fails.</summary>
    [Fact]
    public async Task ShouldRetryMembershipUpdateGivenCallbackFailureAfterCursorProgress()
    {
        // Arrange
        var directory = new MembershipChangeDirectory();
        var runner = new MultiTenantRunner(directory,
            new MultiTenantRunnerOptions { RestartInterval = TimeSpan.FromMilliseconds(10) });
        var alpha = new TenantId("alpha");
        var attempts = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new ConcurrentDictionary<TenantId, int>();
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunMembershipAsync(tenant =>
        {
            if (tenant == alpha && Interlocked.Increment(ref attempts) == 1)
                throw new IOException("membership update failed");

            if (tenant == alpha)
                started.TrySetResult();
        }, tenant => stopped.AddOrUpdate(tenant, 1, static (_, count) => count + 1), cancellation.Token);

        // Act
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await AwaitRunAsync(run);

        // Assert
        Assert.Equal(2, attempts);
        Assert.Equal(1, stopped[alpha]);
    }

    /// <summary>The runner uses one optional cursor and never mixes it with the legacy contract.</summary>
    [Fact]
    public async Task ShouldPreferOneResumableCursorGivenRunnerLifetime()
    {
        // Arrange
        var directory = new ResumableProbeDirectory();
        var clock = new WaitingClock();
        var runner = new MultiTenantRunner(directory, timeProvider: clock);
        var started = new TaskCompletionSource<TenantId>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();

        // Act
        var run = runner.RunAsync((tenant, token) =>
        {
            _ = started.TrySetResult(tenant);
            return WaitForCancellationAsync(token);
        }, (_, _) => Task.CompletedTask, cancellation.Token);

        // Assert
        Assert.Equal(new TenantId("cursor"), await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.Scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(1, directory.OpenCount);
        Assert.Equal(1, directory.Cursor.ReadCount);
        Assert.Equal(0, directory.SnapshotCount);
        Assert.Equal(0, directory.WatchCount);

        cancellation.Cancel();
        await AwaitRunAsync(run);
    }

    /// <summary>A transient cursor creation failure does not end a tenant workload runner.</summary>
    [Fact]
    public async Task ShouldRetryCursorCreationGivenTransientFailure()
    {
        // Arrange
        var directory = new TransientCursorOpenDirectory();
        var runner = new MultiTenantRunner(directory,
            new MultiTenantRunnerOptions { RestartInterval = TimeSpan.FromMilliseconds(10) });
        var started = new TaskCompletionSource<TenantId>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunAsync((tenant, token) =>
        {
            _ = started.TrySetResult(tenant);
            return WaitForCancellationAsync(token);
        }, (_, _) => Task.CompletedTask, cancellation.Token);

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            var first = await Task.WhenAny(run, started.Task)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            if (first == run)
                await run;

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            await AwaitRunAsync(run);
        });

        // Assert
        Assert.Null(exception);
        Assert.Equal(new TenantId("acme"), await started.Task);
        Assert.Equal(2, directory.OpenCount);
    }

    /// <summary>A transient cursor creation failure does not end Portia's membership observer.</summary>
    [Fact]
    public async Task ShouldRetryMembershipCursorCreationGivenTransientFailure()
    {
        // Arrange
        var interval = TimeSpan.FromMilliseconds(10);
        var directory = new TransientCursorOpenDirectory();
        var clock = new ManualTestClock();
        var runner = new MultiTenantRunner(directory,
            new MultiTenantRunnerOptions { RestartInterval = interval }, timeProvider: clock);
        var tenant = new TenantId("acme");
        var started = new ConcurrentBag<TenantId>();
        var stopped = new ConcurrentBag<TenantId>();
        var startedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunMembershipAsync(current =>
        {
            started.Add(current);
            _ = startedSignal.TrySetResult();
        }, stopped.Add, cancellation.Token);
        var retryDelay = TimeSpan.Zero;

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            retryDelay = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            clock.Advance(retryDelay);
            var first = await Task.WhenAny(run, startedSignal.Task)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            if (first == run)
                await run;

            await startedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            await AwaitRunAsync(run);
        });

        // Assert
        Assert.Null(exception);
        Assert.Contains(tenant, started);
        Assert.Contains(tenant, stopped);
        Assert.Equal(2, directory.OpenCount);
        Assert.Equal(interval, retryDelay);
    }

    /// <summary>A removal recorded during a cursor outage is applied after the same cursor reconnects.</summary>
    [Fact]
    public async Task ShouldStopTenantGivenRemovalWhileResumableCursorIsDisconnected()
    {
        // Arrange
        var directory = new DisconnectingCursorDirectory();
        var clock = new ManualTestClock();
        var runner = new MultiTenantRunner(directory, timeProvider: clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<TenantId>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunAsync(async (tenant, token) =>
        {
            _ = tenant;
            _ = started.TrySetResult();
            await WaitForCancellationAsync(token);
        }, (tenant, stopToken) =>
        {
            _ = stopToken;
            _ = stopped.TrySetResult(tenant);
            return Task.CompletedTask;
        }, cancellation.Token);

        // Act
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        directory.RemovedWhileDisconnected = true;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new TenantId("acme"), await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(1, directory.OpenCount);
        Assert.Equal(2, directory.Cursor.ReadCount);

        cancellation.Cancel();
        await AwaitRunAsync(run);
    }

    /// <summary>A cursor resumes its own offset while a separately opened cursor starts independently.</summary>
    [Fact]
    public async Task ShouldResumeAtNextOffsetAndKeepCursorsIndependentGivenSeparateCursors()
    {
        // Arrange
        var store = new InMemoryEventStore();
        await RegisterTenantAsync(store, "acme");
        var directory = CreateDirectory(store);
        await using var first = await directory.OpenCursorAsync(TestContext.Current.CancellationToken);

        // Act
        await using var second = await directory.OpenCursorAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("acme")),
            await ReadOneAsync(first));
        Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("acme")),
            await ReadOneAsync(second));

        await DeregisterTenantAsync(store, "acme");
        Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Removed, new TenantId("acme")),
            await ReadOneAsync(first));
        Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Removed, new TenantId("acme")),
            await ReadOneAsync(second));
    }

    /// <summary>
    ///     A commit notification is only a wakeup. When a reconnect or bounded subscription buffer
    ///     drops it, the poll interval still re-reads durable state so a new tenant is discovered.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldDiscoverTenantAfterPollIntervalGivenLostNotification(bool useCursor)
    {
        // Arrange
        var pollInterval = TimeSpan.FromSeconds(30);
        var clock = new ManualTestClock();
        var store = new InMemoryEventStore();
        await RegisterTenantAsync(store, "acme");
        var directory = new EventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>(store,
            TenantRegistryPattern, GetTenantId, pollInterval, clock, new DroppingNotifier());
        await using var cursor = await directory.OpenCursorAsync(TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();

        // Act
        await using var reader =
            (useCursor ? cursor.ReadAsync(cancellation.Token) : directory.WatchAsync(cancellation.Token))
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("acme")), reader.Current);

        var pending = reader.MoveNextAsync().AsTask();

        try
        {
            Assert.Equal(pollInterval, await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
            await RegisterTenantAsync(store, "beta");
            clock.Advance(pollInterval);

            Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("beta")),
                reader.Current);
        }
        finally
        {
            // An enumerator cannot be disposed while a move is still pending.
            await cancellation.CancelAsync();
            _ = await Record.ExceptionAsync(() => pending);
        }
    }

    /// <summary>One cursor cannot be enumerated by two consumers at the same time.</summary>
    [Fact]
    public async Task ShouldRejectConcurrentEnumerationGivenOneResumableCursor()
    {
        // Arrange
        var clock = new WaitingClock();
        var store = new InMemoryEventStore();
        var directory = new EventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>(store,
            TenantRegistryPattern, GetTenantId, timeProvider: clock);
        await using var cursor = await directory.OpenCursorAsync(TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        await using var first = cursor.ReadAsync(cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var pending = first.MoveNextAsync().AsTask();
        _ = await clock.Scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        await using var second = cursor.ReadAsync(cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => second.MoveNextAsync().AsTask());

        Assert.Equal("A tenant directory cursor supports only one active enumeration.", error.Message);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    /// <summary>A subscription completing after cursor disposal is rejected and released before any read.</summary>
    [Fact]
    public async Task ShouldReleaseSubscriptionGivenCursorDisposedWhileSubscribing()
    {
        // Arrange
        var source = new GatedCursorSource();
        var directory = new EventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>(source,
            TenantRegistryPattern, GetTenantId, notifier: source);
        var cursor = await directory.OpenCursorAsync(TestContext.Current.CancellationToken);
        var reader = cursor.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var pending = reader.MoveNextAsync().AsTask();
        await source.SubscribeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await cursor.DisposeAsync();
        source.ReleaseSubscription();
        var firstCompletion = await Task.WhenAny(pending, source.ReadStarted.Task)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        source.ReleaseRead();
        var error = await Record.ExceptionAsync(() => pending);

        // Act
        await reader.DisposeAsync();

        // Assert
        Assert.Same(pending, firstCompletion);
        _ = Assert.IsType<ObjectDisposedException>(error);
        Assert.Equal(1, source.DisposalCount);
    }

    /// <summary>A broken cursor read disposes its subscription and resumes after its last durable offset.</summary>
    [Fact]
    public async Task ShouldSubscribeBeforeReadingAndRecreateCursorGivenFailure()
    {
        // Arrange
        var source = new CursorSource();
        source.Add(new TenantRegistered("acme"));
        var directory = new EventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>(source,
            TenantRegistryPattern, GetTenantId, notifier: source);

        // Act
        await using var cursor = await directory.OpenCursorAsync(TestContext.Current.CancellationToken);

        // Assert
        await using (var first = cursor.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await first.MoveNextAsync());
            Assert.Equal(TenantLifecycleChangeKind.Added, first.Current.Kind);
            _ = await Assert.ThrowsAsync<IOException>(() => first.MoveNextAsync().AsTask());
        }

        Assert.Equal(1, source.DisposalCount);
        source.Add(new TenantDeregistered("acme"));
        await using (var resumed = cursor.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await resumed.MoveNextAsync());
            Assert.Equal(new TenantLifecycleChange(TenantLifecycleChangeKind.Removed, new TenantId("acme")),
                resumed.Current);
        }

        Assert.Equal([0UL, 1UL, 1UL], source.RequestedOffsets);
        Assert.Equal(2, source.SubscriptionCount);
        Assert.Equal(2, source.DisposalCount);
        Assert.True(source.AllReadsHadSubscription);
    }

    /// <summary>A tenant workload that ignores removal cancellation faults after the configured deadline.</summary>
    [Fact]
    public async Task ShouldFaultRemovalGivenWorkloadIgnoringCancellation()
    {
        // Arrange
        var directory = new RemovalDirectory();
        var clock = new ManualTestClock();
        var timeout = TimeSpan.FromSeconds(5);
        var runner = new MultiTenantRunner(directory, new MultiTenantRunnerOptions
        {
            TenantStopTimeout = timeout
        }, null, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = runner.RunAsync((_, _) =>
        {
            _ = started.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
        }, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        directory.Remove();

        // Assert
        Assert.Equal(timeout, await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        clock.Advance(timeout);
        var error = await Assert.ThrowsAsync<TenantStopTimeoutException>(() => run);

        Assert.Equal(new TenantId("acme"), error.TenantId);
        Assert.Equal(timeout, error.Timeout);
    }

    /// <summary>Workload cancellation and its stop callback consume one shared removal budget.</summary>
    [Fact]
    public async Task ShouldShareOneRemovalDeadlineGivenWorkloadAndStopCallback()
    {
        // Arrange
        var directory = new RemovalDirectory();
        var clock = new ManualTestClock();
        var options = new MultiTenantRunnerOptions { TenantStopTimeout = TimeSpan.FromSeconds(5) };
        var runner = new MultiTenantRunner(directory, options, null, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEntered =
            new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = runner.RunAsync(async (tenant, token) =>
        {
            _ = tenant;
            _ = started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), clock, CancellationToken.None);
            }
        }, (tenant, token) =>
        {
            _ = tenant;
            _ = stopEntered.TrySetResult(token);
            return Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
        }, TestContext.Current.CancellationToken);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        directory.Remove();

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(5), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(3), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(3));
        var stopToken = await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(stopToken.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(2));
        _ = await Assert.ThrowsAsync<TenantStopTimeoutException>(() => run);
        Assert.True(stopToken.IsCancellationRequested);
    }

    /// <summary>
    ///     Host cancellation during normal removal is not reported as a tenant timeout, even when the
    ///     workload outlasts the shutdown grace.
    /// </summary>
    [Fact]
    public async Task ShouldNotReportTenantTimeoutGivenHostCancellationDuringRemoval()
    {
        // Arrange
        var directory = new RemovalDirectory();
        var clock = new ManualTestClock();
        var runner = new MultiTenantRunner(directory, new MultiTenantRunnerOptions(), null, clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunAsync((_, _) =>
        {
            _ = started.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
        }, (_, _) => Task.CompletedTask, cancellation.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        directory.Remove();

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(5), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        cancellation.Cancel();
        Assert.Equal(new MultiTenantRunnerOptions().ShutdownGrace, await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        clock.Advance(new MultiTenantRunnerOptions().ShutdownGrace);

        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    /// <summary>
    ///     Host cancellation that interrupts a removal hands the tenant to shutdown: its stop callback
    ///     still waits for the workload, and the run does not end while the workload is running.
    /// </summary>
    [Fact]
    public async Task ShouldObserveWorkloadBeforeStopCallbackGivenHostCancellationDuringRemoval()
    {
        // Arrange
        var directory = new RemovalDirectory();
        var clock = new ManualTestClock();
        var grace = TimeSpan.FromSeconds(7);
        var runner = new MultiTenantRunner(directory, new MultiTenantRunnerOptions { ShutdownGrace = grace }, null,
            clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = 0;
        using var cancellation = new CancellationTokenSource();
        var run = runner.RunAsync(async (tenant, token) =>
        {
            _ = tenant;
            _ = started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await release.Task;
                Volatile.Write(ref exited, 1);
            }
        }, (_, _) =>
        {
            _ = stopped.TrySetResult(Volatile.Read(ref exited) == 1);
            return Task.CompletedTask;
        }, cancellation.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        directory.Remove();
        Assert.Equal(TimeSpan.FromSeconds(5), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));

        // Act
        await cancellation.CancelAsync();

        // Assert
        Assert.Equal(grace, await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        Assert.False(stopped.Task.IsCompleted);
        Assert.False(run.IsCompleted);
        release.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    /// <summary>Every configurable runner duration must be strictly positive.</summary>
    /// <param name="option">The runner option set to zero.</param>
    [Theory]
    [InlineData(nameof(MultiTenantRunnerOptions.RestartInterval))]
    [InlineData(nameof(MultiTenantRunnerOptions.ShutdownGrace))]
    [InlineData(nameof(MultiTenantRunnerOptions.TenantStopTimeout))]
    public void ShouldRejectOptionsGivenNonPositiveRunnerDurations(string option)
    {
        // Arrange
        var directory = new RemovalDirectory();
        var options = new MultiTenantRunnerOptions();

        switch (option)
        {
            case nameof(MultiTenantRunnerOptions.RestartInterval):
                options.RestartInterval = TimeSpan.Zero;
                break;
            case nameof(MultiTenantRunnerOptions.ShutdownGrace):
                options.ShutdownGrace = TimeSpan.Zero;
                break;
            default:
                options.TenantStopTimeout = TimeSpan.Zero;
                break;
        }

        // Act

        var exception = Record.Exception(() => new MultiTenantRunner(directory, options));

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(exception);
    }

    /// <summary>The concurrent tenant-start limit must be strictly positive.</summary>
    /// <param name="maximumConcurrentStarts">The invalid start limit.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ShouldRejectOptionsGivenNonPositiveMaximumConcurrentStarts(int maximumConcurrentStarts)
    {
        // Arrange
        var directory = new RemovalDirectory();
        var options = new MultiTenantRunnerOptions { MaximumConcurrentStarts = maximumConcurrentStarts };

        // Act
        var exception = Record.Exception(() => new MultiTenantRunner(directory, options));

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(exception);
    }

    static EventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>
        CreateDirectory(InMemoryEventStore store) =>
        new(store, TenantRegistryPattern, GetTenantId, TimeSpan.FromMilliseconds(10));

    static TenantId GetTenantId(DomainEvent ev) => ev switch
    {
        TenantRegistered r => new TenantId(r.TenantId),
        TenantDeregistered d => new TenantId(d.TenantId),
        _ => throw new InvalidOperationException($"Unexpected event type '{ev.GetType()}'.")
    };

    async Task RegisterTenantAsync(InMemoryEventStore store, string tenantId) =>
        await AppendAsync(store, new TenantRegistered(tenantId));

    async Task DeregisterTenantAsync(InMemoryEventStore store, string tenantId) =>
        await AppendAsync(store, new TenantDeregistered(tenantId));

    async Task AppendAsync(InMemoryEventStore store, DomainEvent ev)
    {
        var version = _registryVersions.GetOrCreateValue(store);
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), Uuid.CreateVersion4(), version.Value + 1,
            DateTimeOffset.UtcNow));
        await store.AppendAsync(RegistryStream, version.Value, [ev]);
        version.Value++;
    }

    static Task WaitForCancellationAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource();
        _ = ct.Register(() => tcs.TrySetCanceled(ct));
        return tcs.Task;
    }

    static async Task<List<TenantId>> ReadActiveTenantsAsync(
        EventSourcedTenantDirectory<TenantRegistered, TenantDeregistered> directory)
    {
        var tenants = new List<TenantId>();

        await foreach (var tenantId in directory.GetActiveTenantsAsync())
            tenants.Add(tenantId);

        return tenants;
    }

    sealed class CountingEventReader(IDomainEventReader inner) : IDomainEventReader
    {
        public List<EventCursor> Cursors { get; } = [];

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset,
            CancellationToken ct
        ) => inner.ReadAsync(stream, fromOffset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            CancellationToken ct
        )
        {
            Cursors.Add(cursor);
            return inner.ReadAsync(pattern, cursor, ct);
        }
    }

    static async Task<TenantLifecycleChange> ReadOneAsync(ITenantDirectoryCursor cursor)
    {
        await using var reader = cursor.ReadAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        return reader.Current;
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            await Task.Delay(10);
        }
    }

    static async Task AwaitRunAsync(Task run)
    {
        try
        {
            await run;
        }
        catch (OperationCanceledException)
        {
            // Expected once the driving CancellationTokenSource is cancelled.
        }
    }

    sealed class StartTrackingTenantDirectory(TenantId[] tenants) : ITenantDirectory
    {
        public TaskCompletionSource WatchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<TenantId> GetActiveTenantsAsync(
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            foreach (var tenant in tenants)
            {
                ct.ThrowIfCancellationRequested();
                yield return tenant;
            }

            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<TenantLifecycleChange> WatchAsync(
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            _ = WatchStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            yield break;
        }
    }

    sealed class WaitingClock : TimeProvider
    {
        public TaskCompletionSource<TimeSpan> Scheduled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _ = Scheduled.TrySetResult(dueTime);
            return new WaitingTimer();
        }

        sealed class WaitingTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    sealed class ResumableProbeDirectory : IResumableTenantDirectory
    {
        public ProbeCursor Cursor { get; } = new();
        public int OpenCount { get; private set; }
        public int SnapshotCount { get; private set; }
        public int WatchCount { get; private set; }

        public ValueTask<ITenantDirectoryCursor> OpenCursorAsync(CancellationToken ct = default)
        {
            OpenCount++;
            return ValueTask.FromResult<ITenantDirectoryCursor>(Cursor);
        }

        public async IAsyncEnumerable<TenantId> GetActiveTenantsAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            SnapshotCount++;
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<TenantLifecycleChange> WatchAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            WatchCount++;
            await Task.CompletedTask;
            yield break;
        }

        public sealed class ProbeCursor : ITenantDirectoryCursor
        {
            public int ReadCount { get; private set; }

            public async IAsyncEnumerable<TenantLifecycleChange> ReadAsync(
                [EnumeratorCancellation] CancellationToken ct = default)
            {
                ReadCount++;

                if (ReadCount == 1)
                    yield return new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("cursor"));

                await Task.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    sealed class TransientCursorOpenDirectory : IResumableTenantDirectory
    {
        int _openCount;

        public int OpenCount => Volatile.Read(ref _openCount);

        public ValueTask<ITenantDirectoryCursor> OpenCursorAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            if (Interlocked.Increment(ref _openCount) == 1)
                return ValueTask.FromException<ITenantDirectoryCursor>(new IOException("Transient cursor creation failure."));

            return ValueTask.FromResult<ITenantDirectoryCursor>(new Cursor());
        }

        public IAsyncEnumerable<TenantId> GetActiveTenantsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TenantLifecycleChange> WatchAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        sealed class Cursor : ITenantDirectoryCursor
        {
            public async IAsyncEnumerable<TenantLifecycleChange> ReadAsync(
                [EnumeratorCancellation] CancellationToken ct = default
            )
            {
                yield return new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("acme"));
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    sealed class MembershipChangeDirectory : IResumableTenantDirectory
    {
        public TaskCompletionSource ChangesDelivered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<ITenantDirectoryCursor> OpenCursorAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<ITenantDirectoryCursor>(new Cursor(this));

        public IAsyncEnumerable<TenantId> GetActiveTenantsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TenantLifecycleChange> WatchAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        sealed class Cursor(MembershipChangeDirectory owner) : ITenantDirectoryCursor
        {
            readonly TenantLifecycleChange[] _changes =
            [
                Added("alpha"), Added("alpha"), Added("beta"), Removed("alpha"), Removed("alpha")
            ];
            int _offset;

            public async IAsyncEnumerable<TenantLifecycleChange> ReadAsync(
                [EnumeratorCancellation] CancellationToken ct = default
            )
            {
                while (_offset < _changes.Length)
                    yield return _changes[_offset++];

                owner.ChangesDelivered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                yield break;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            static TenantLifecycleChange Added(string tenant) =>
                new(TenantLifecycleChangeKind.Added, new TenantId(tenant));

            static TenantLifecycleChange Removed(string tenant) =>
                new(TenantLifecycleChangeKind.Removed, new TenantId(tenant));
        }
    }

    sealed class RemovalDirectory : IResumableTenantDirectory
    {
        readonly Channel<TenantLifecycleChange> _changes =
            Channel.CreateUnbounded<TenantLifecycleChange>();

        public ValueTask<ITenantDirectoryCursor> OpenCursorAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<ITenantDirectoryCursor>(new Cursor(_changes.Reader));

        public async IAsyncEnumerable<TenantId> GetActiveTenantsAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<TenantLifecycleChange> WatchAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public void Remove() => _ = _changes.Writer.TryWrite(
            new TenantLifecycleChange(TenantLifecycleChangeKind.Removed, new TenantId("acme")));

        sealed class Cursor(ChannelReader<TenantLifecycleChange> changes)
            : ITenantDirectoryCursor
        {
            public async IAsyncEnumerable<TenantLifecycleChange> ReadAsync(
                [EnumeratorCancellation] CancellationToken ct = default)
            {
                yield return new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("acme"));

                await foreach (var change in changes.ReadAllAsync(ct))
                    yield return change;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    sealed class DisconnectingCursorDirectory : IResumableTenantDirectory
    {
        public ProbeCursor Cursor { get; } = new();
        public int OpenCount { get; private set; }

        public bool RemovedWhileDisconnected
        {
            set => Cursor.RemovedWhileDisconnected = value;
        }

        public ValueTask<ITenantDirectoryCursor> OpenCursorAsync(CancellationToken ct = default)
        {
            OpenCount++;
            return ValueTask.FromResult<ITenantDirectoryCursor>(Cursor);
        }

        public IAsyncEnumerable<TenantId> GetActiveTenantsAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("Legacy snapshot must not be used.");

        public IAsyncEnumerable<TenantLifecycleChange> WatchAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("Legacy watch must not be used.");

        public sealed class ProbeCursor : ITenantDirectoryCursor
        {
            public int ReadCount { get; private set; }
            public bool RemovedWhileDisconnected { get; set; }

            public async IAsyncEnumerable<TenantLifecycleChange> ReadAsync(
                [EnumeratorCancellation] CancellationToken ct = default)
            {
                ReadCount++;

                if (ReadCount == 1)
                {
                    yield return new TenantLifecycleChange(TenantLifecycleChangeKind.Added, new TenantId("acme"));
                    throw new IOException("Directory disconnected.");
                }


                if (RemovedWhileDisconnected)
                {
                    yield return new TenantLifecycleChange(TenantLifecycleChangeKind.Removed, new TenantId("acme"));
                    RemovedWhileDisconnected = false;
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    sealed class CursorSource : IDomainEventReader, IDomainEventNotifier
    {
        readonly List<DomainEventRecord> _records = [];
        int _activeSubscriptions;
        int _disposalCount;
        int _failFirstWait = 1;
        int _subscriptionCount;

        public bool AllReadsHadSubscription { get; private set; } = true;
        public int DisposalCount => Volatile.Read(ref _disposalCount);
        public List<ulong> RequestedOffsets { get; } = [];
        public int SubscriptionCount => Volatile.Read(ref _subscriptionCount);

        public ValueTask<IDomainEventSubscription> SubscribeAsync(
            EventStreamPattern pattern,
            CancellationToken ct = default
        )
        {
            _ = Interlocked.Increment(ref _subscriptionCount);
            _ = Interlocked.Increment(ref _activeSubscriptions);
            return ValueTask.FromResult<IDomainEventSubscription>(new CursorSubscription(this));
        }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset = 0,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            var fromOffset = cursor == EventCursor.Start ? 0 : ulong.Parse(cursor.Value!, CultureInfo.InvariantCulture);
            RequestedOffsets.Add(fromOffset);
            AllReadsHadSubscription &= Volatile.Read(ref _activeSubscriptions) > 0;

            foreach (var record in _records.Where(record => record.ResourceOffset >= fromOffset).ToArray())
            {
                ct.ThrowIfCancellationRequested();
                yield return record;
            }


            await Task.CompletedTask;
        }

        public void Add(DomainEvent ev)
        {
            var offset = (ulong)_records.Count;
            ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), Uuid.CreateVersion4(), offset + 1,
                DateTimeOffset.UtcNow));
            _records.Add(new DomainEventRecord(RegistryStream, ev, offset,
                new EventCursor((offset + 1).ToString(CultureInfo.InvariantCulture))));
        }

        sealed class CursorSubscription(CursorSource owner) : IDomainEventSubscription
        {
            int _disposed;

            public ValueTask WaitAsync(CancellationToken ct = default)
            {
                if (Interlocked.Exchange(ref owner._failFirstWait, 0) != 0)
                    throw new IOException("Cursor watch failed.");

                return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, ct));
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _ = Interlocked.Decrement(ref owner._activeSubscriptions);
                    _ = Interlocked.Increment(ref owner._disposalCount);
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    sealed class DroppingNotifier : IDomainEventNotifier
    {
        public ValueTask<IDomainEventSubscription> SubscribeAsync(
            EventStreamPattern pattern,
            CancellationToken ct = default
        ) => ValueTask.FromResult<IDomainEventSubscription>(new Subscription());

        sealed class Subscription : IDomainEventSubscription
        {
            public ValueTask WaitAsync(CancellationToken ct = default) =>
                new(Task.Delay(Timeout.InfiniteTimeSpan, ct));

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    sealed class GatedCursorSource : IDomainEventReader, IDomainEventNotifier
    {
        readonly TaskCompletionSource _allowRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _allowSubscription = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _disposalCount;

        public int DisposalCount => Volatile.Read(ref _disposalCount);
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SubscribeStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<IDomainEventSubscription> SubscribeAsync(
            EventStreamPattern pattern,
            CancellationToken ct = default
        )
        {
            _ = SubscribeStarted.TrySetResult();
            await _allowSubscription.Task.WaitAsync(ct);
            return new Subscription(this);
        }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset = 0,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            _ = ReadStarted.TrySetResult();
            await _allowRead.Task.WaitAsync(ct);
            yield break;
        }

        public void ReleaseRead() => _ = _allowRead.TrySetResult();

        public void ReleaseSubscription() => _ = _allowSubscription.TrySetResult();

        sealed class Subscription(GatedCursorSource owner) : IDomainEventSubscription
        {
            int _disposed;

            public ValueTask WaitAsync(CancellationToken ct = default) =>
                ValueTask.FromException(new IOException("Disposed cursor began reading."));

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _ = Interlocked.Increment(ref owner._disposalCount);
                }

                return ValueTask.CompletedTask;
            }
        }
    }
}
