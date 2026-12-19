using System.Collections;
using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>
///     Verifies the coordinator that lets projectors and reactors run with no coordination
///     infrastructure at all. Before it existed, <c>AddProjector</c>/<c>AddReactor</c> plus
///     <c>AddWorkers()</c> could not start a single workload unless Fitz supplied an
///     <see cref="IWorkloadCoordinator" />, which is why the low-level hosting extensions existed.
/// </summary>
public sealed class SingleProcessWorkloadCoordinatorTests
{
    /// <summary>The builder passes the configured startup limit to its single-process coordinator.</summary>
    [Fact]
    public void ShouldConfigureSingleProcessStartupConcurrencyGivenBuilder()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia().UseSingleProcessWorkloads(maximumConcurrentStarts: 3);
        using var provider = services.BuildServiceProvider();
        var coordinator = provider.GetRequiredService<IWorkloadCoordinator>();

        // Assert
        Assert.Equal(3, Assert.IsType<SingleProcessWorkloadCoordinator>(coordinator).MaximumConcurrentStarts);
    }

    /// <summary>Default synchronous startup admission follows processor count with an eight-start ceiling.</summary>
    [Fact]
    public void ShouldUseProcessorSizedStartupDefaultGivenNoConfiguration()
    {
        // Arrange
        var expected = HostResourceCapacity.MaximumConcurrentStarts(8);

        // Act
        var coordinator = new SingleProcessWorkloadCoordinator();

        // Assert
        Assert.Equal(expected, coordinator.MaximumConcurrentStarts);
    }

    /// <summary>A host CPU quota overrides the visible processor count for startup ceilings.</summary>
    [Theory]
    [InlineData(240, 50000, 100000, 1)]
    [InlineData(240, 150000, 100000, 2)]
    [InlineData(240, -1, 100000, 240)]
    public void ShouldDeriveEffectiveProcessorCountGivenCpuQuota(
        int visible,
        long quota,
        long period,
        int expected
    )
    {
        // Arrange
        // Act
        var effective = HostResourceCapacity.EffectiveProcessorCount(visible, quota, period);

        // Assert
        Assert.Equal(expected, effective);
    }

    /// <summary>Startup admission rejects nonpositive concurrency limits.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ShouldRejectNonpositiveStartupConcurrencyGivenConfiguration(int maximumConcurrentStarts)
    {
        // Arrange
        var value = maximumConcurrentStarts;

        // Act
        var exception = Record.Exception(() => new SingleProcessWorkloadCoordinator(
            maximumConcurrentStarts: value));

        // Assert
        var argument = Assert.IsType<ArgumentOutOfRangeException>(exception);
        Assert.Equal("maximumConcurrentStarts", argument.ParamName);
    }

    /// <summary>Owns and runs a workload present in the opening snapshot.</summary>
    [Fact]
    public async Task ShouldRunWorkloadGivenWorkloadDeclaredBeforeStart()
    {
        // Arrange
        var coordinator = new SingleProcessWorkloadCoordinator(TimeSpan.FromMilliseconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = new CancellationTokenSource();

        var run = coordinator.RunAsync(
            () => [new WorkloadIdentity("only")],
            async (identity, ct) =>
            {
                _ = identity;
                _ = started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            lifetime.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        await lifetime.CancelAsync();

        // Assert
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    /// <summary>A synchronous startup block cannot prevent sibling workloads from starting.</summary>
    [Fact]
    public async Task ShouldStartEveryWorkloadGivenOneCallbackBlocksSynchronously()
    {
        // Arrange
        var coordinator = new SingleProcessWorkloadCoordinator(TimeSpan.FromMilliseconds(10),
            maximumConcurrentStarts: 2);
        WorkloadIdentity[] workloads = [new("first"), new("second")];
        var starts = 0;
        using var release = new ManualResetEventSlim();
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => workloads, (_, _) =>
        {
            _ = Interlocked.Increment(ref starts);
            release.Wait(CancellationToken.None);
            return Task.CompletedTask;
        }, lifetime.Token);

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            while (Volatile.Read(ref starts) < workloads.Length)
                await Task.Delay(10, timeout.Token);
        });

        // Assert
        release.Set();
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken));
        Assert.Null(error);
        Assert.Equal(workloads.Length, Volatile.Read(ref starts));
    }

    /// <summary>Configured startup admission limits simultaneous synchronous workload initialization.</summary>
    [Fact]
    public async Task ShouldBoundSynchronousStartupGivenConfiguredConcurrency()
    {
        // Arrange
        const int maximumConcurrentStarts = 2;
        var workloads = Enumerable.Range(0, 8)
            .Select(index => new WorkloadIdentity($"workload-{index}")).ToArray();
        var coordinator = new SingleProcessWorkloadCoordinator(TimeSpan.FromMilliseconds(10),
            maximumConcurrentStarts: maximumConcurrentStarts);
        var starts = 0;
        var activeStarts = 0;
        var peakStarts = 0;
        var firstWaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new object();
        using var releaseSynchronousStart = new ManualResetEventSlim();
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => workloads, (identity, ct) =>
        {
            _ = identity;

            lock (sync)
            {
                activeStarts++;
                peakStarts = Math.Max(peakStarts, activeStarts);
            }

            var started = Interlocked.Increment(ref starts);

            if (started == maximumConcurrentStarts)
                _ = firstWaveStarted.TrySetResult();

            if (started == workloads.Length)
                _ = allStarted.TrySetResult();

            releaseSynchronousStart.Wait(ct);

            lock (sync)
                activeStarts--;

            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, lifetime.Token);
        var startsBeforeRelease = 0;
        Exception? runError = null;

        // Act
        try
        {
            await firstWaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            startsBeforeRelease = Volatile.Read(ref starts);
            releaseSynchronousStart.Set();
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await lifetime.CancelAsync();
            runError = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken));
        }
        finally
        {
            releaseSynchronousStart.Set();
            await lifetime.CancelAsync();
            _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken));
        }

        // Assert
        Assert.Equal(maximumConcurrentStarts, startsBeforeRelease);
        Assert.Equal(workloads.Length, Volatile.Read(ref starts));
        Assert.Equal(maximumConcurrentStarts, peakStarts);
        Assert.IsAssignableFrom<OperationCanceledException>(runError);
    }

    /// <summary>Workloads awaiting startup admission have no execution to stop.</summary>
    [Fact]
    public async Task ShouldReportOnlyAdmittedWorkloadGivenShutdownWhileStartupIsBlocked()
    {
        // Arrange
        var clock = new ManualTestClock();
        var coordinator = new SingleProcessWorkloadCoordinator(TimeSpan.FromMinutes(1), clock,
            maximumConcurrentStarts: 1);
        var workloads = Enumerable.Range(0, 64).Select(index => new WorkloadIdentity($"workload-{index}")).ToArray();
        var entered = new TaskCompletionSource<WorkloadIdentity>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var lifetime = new CancellationTokenSource();
        var ct = TestContext.Current.CancellationToken;
        var run = coordinator.RunAsync(() => workloads, (identity, _) =>
        {
            entered.TrySetResult(identity);
            release.Wait(ct);
            return Task.CompletedTask;
        }, lifetime.Token);
        var admitted = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        _ = await clock.WaitForDelayAsync(ct);

        // Act
        Exception? error;

        try
        {
            await lifetime.CancelAsync();
            clock.Advance(await clock.WaitForDelayAsync(ct));
            error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            release.Set();
        }

        // Assert
        var failures = Assert.IsType<AggregateException>(error).Flatten().InnerExceptions;
        var timeout = Assert.Single(failures.OfType<WorkloadTerminationTimeoutException>());
        Assert.Equal([admitted], timeout.Workloads);
    }

    /// <summary>Membership changes remove deferred workloads even when every startup slot is busy.</summary>
    [Fact]
    public async Task ShouldSkipDeferredWorkloadGivenRemovalWhileStartupIsBlocked()
    {
        // Arrange
        var clock = new ManualTestClock();
        var interval = TimeSpan.FromMinutes(1);
        var coordinator = new SingleProcessWorkloadCoordinator(interval, clock, maximumConcurrentStarts: 1);
        WorkloadIdentity[] snapshot = [new("a"), new("b"), new("c")];
        var started = new ConcurrentQueue<WorkloadIdentity>();
        var first = new TaskCompletionSource<WorkloadIdentity>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retained = new TaskCompletionSource<WorkloadIdentity>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var lifetime = new CancellationTokenSource();
        var ct = TestContext.Current.CancellationToken;
        var run = coordinator.RunAsync(() => Volatile.Read(ref snapshot), (identity, token) =>
        {
            started.Enqueue(identity);

            if (first.TrySetResult(identity))
                release.Wait(token);
            else
                retained.TrySetResult(identity);

            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, lifetime.Token);
        var admitted = await first.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var kept = snapshot.First(identity => identity != admitted);
        _ = await clock.WaitForDelayAsync(ct);

        // Act
        WorkloadIdentity next;

        try
        {
            Volatile.Write(ref snapshot, [admitted, kept]);
            clock.Advance(interval);
            _ = await clock.WaitForDelayAsync(ct);
            release.Set();
            next = await retained.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            release.Set();
            await lifetime.CancelAsync();
            _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // Assert
        Assert.Equal(kept, next);
        Assert.Equal([admitted, kept], started);
    }

    /// <summary>
    ///     A per-tenant workload only appears once its tenant does, so ownership has to be reconciled
    ///     after start rather than captured once from the opening snapshot.
    /// </summary>
    [Fact]
    public async Task ShouldStartAndCancelWorkloadsGivenWorkloadAppearingAfterStartAndOneDisappearing()
    {
        // Arrange
        var coordinator = new SingleProcessWorkloadCoordinator(TimeSpan.FromMilliseconds(10));
        var declared = new ConcurrentDictionary<WorkloadIdentity, bool> { [new WorkloadIdentity("first")] = true };
        var running = new ConcurrentDictionary<string, bool>();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = new CancellationTokenSource();

        var run = coordinator.RunAsync(
            () => [.. declared.Keys],
            async (identity, ct) =>
            {
                running[identity.Name] = true;

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    running[identity.Name] = false;

                    if (identity.Name == "second")
                    {
                        _ = cancelled.TrySetResult();
                    }
                }
            },
            lifetime.Token);

        await WaitUntilAsync(() => running.GetValueOrDefault("first"));

        // A tenant arrives after the coordinator is already running.
        var second = new WorkloadIdentity("second", new TenantId("acme"));
        declared[second] = true;
        await WaitUntilAsync(() => running.GetValueOrDefault("second"));

        // ...and then goes away. Its callback must be cancelled and awaited.
        _ = declared.TryRemove(second, out _);

        // Act
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.False(running["second"]);
        Assert.True(running["first"]);

        await lifetime.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await WaitUntilAsync(() => !running["first"]);
    }

    /// <summary>
    ///     Workloads that fault together end coordination with every fault, and the workloads still
    ///     running are cancelled and awaited rather than abandoned by the second fault.
    /// </summary>
    [Fact]
    public async Task ShouldSurfaceEveryFaultAndReleaseRemainingWorkloadsGivenWorkloadsFaultTogether()
    {
        // Arrange
        var coordinator = new SingleProcessWorkloadCoordinator(TimeSpan.FromMilliseconds(10));
        var running = new ConcurrentDictionary<string, bool>();
        var fault = new TaskCompletionSource();
        var survivorStopped = false;

        var run = coordinator.RunAsync(
            () => [new WorkloadIdentity("a"), new WorkloadIdentity("b"), new WorkloadIdentity("c")],
            async (identity, ct) =>
            {
                running[identity.Name] = true;

                if (identity.Name != "c")
                {
                    await fault.Task;
                    throw new InvalidOperationException($"fault {identity.Name}");
                }


                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    survivorStopped = true;
                }
            }, TestContext.Current.CancellationToken);

        await WaitUntilAsync(() => running.Count == 3);

        // Completes both faulting callbacks synchronously, before the next reconcile observes either.
        // Act
        fault.SetResult();

        // Assert
        var error = await Assert.ThrowsAsync<AggregateException>(() => run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(["fault a", "fault b"],
            error.InnerExceptions.Select(inner => inner.Message).Order(StringComparer.Ordinal));
        Assert.True(survivorStopped);
    }

    /// <summary>
    ///     A workload that ends with its own cancellation, which the coordinator never requested,
    ///     failed: coordination ends with that fault instead of restarting it as a completion.
    /// </summary>
    [Fact]
    public async Task ShouldEndCoordinationGivenWorkloadEndingWithUnrequestedCancellation()
    {
        // Arrange
        var coordinator = new SingleProcessWorkloadCoordinator(TimeSpan.FromMilliseconds(10));
        var starts = 0;

        // Act
        var error = await Record.ExceptionAsync(() => coordinator.RunAsync(
            () => [new WorkloadIdentity("only")],
            async (identity, ct) =>
            {
                _ = identity;
                _ = ct;
                _ = Interlocked.Increment(ref starts);
                await Task.Yield();
                throw new OperationCanceledException("The workload's own operation was cancelled.");
            }, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // Assert
        var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal("The workload's own operation was cancelled.", cancellation.Message);
        Assert.Equal(1, Volatile.Read(ref starts));
    }

    /// <summary>A removed workload that ignores cancellation cannot hold single-process coordination forever.</summary>
    [Fact]
    public async Task ShouldBoundCleanupGivenRemovedWorkloadIgnoringCancellation()
    {
        // Arrange
        var clock = new ManualTestClock();
        var interval = TimeSpan.FromHours(1);
        var stopTimeout = TimeSpan.FromMinutes(5);
        var coordinator = new SingleProcessWorkloadCoordinator(interval, clock);
        var workload = new WorkloadIdentity("stuck");
        WorkloadIdentity[] snapshot = [workload];
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => Volatile.Read(ref snapshot), async (_, _) =>
        {
            started.TrySetResult();
            await release.Task;
        }, lifetime.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var openingDelay = await clock.WaitForDelayAsync(lifetime.Token);
        Exception? error;

        // Act
        try
        {
            Volatile.Write(ref snapshot, []);
            clock.Advance(interval);
            var cleanupDelay = await clock.WaitForDelayAsync(lifetime.Token)
                .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            clock.Advance(cleanupDelay);
            error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3),
                TestContext.Current.CancellationToken));
        }
        finally
        {
            release.TrySetResult();
            await lifetime.CancelAsync();
            _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3),
                TestContext.Current.CancellationToken));
        }

        // Assert
        Assert.Equal(interval, openingDelay);
        var timeout = Assert.IsAssignableFrom<TimeoutException>(error);
        Assert.Contains(workload.Name, timeout.Message, StringComparison.Ordinal);
    }

    /// <summary>Reuses the derived membership set while the same immutable snapshot is returned.</summary>
    [Fact]
    public async Task ShouldReadSnapshotOnceGivenMembershipDoesNotChange()
    {
        // Arrange
        var clock = new ManualTestClock();
        var coordinator = new SingleProcessWorkloadCoordinator(TimeSpan.FromMinutes(1), clock);
        var snapshot = new CountingWorkloadSnapshot([]);
        using var lifetime = new CancellationTokenSource();
        var run = coordinator.RunAsync(() => snapshot, (_, _) => Task.CompletedTask, lifetime.Token);
        var observations = 0;
        Exception? error = null;

        try
        {
            var openingDelay = await clock.WaitForDelayAsync(lifetime.Token);

            // Act
            clock.Advance(openingDelay);
            _ = await clock.WaitForDelayAsync(lifetime.Token);
            observations = snapshot.EnumerationCount;
        }
        finally
        {
            if (!lifetime.IsCancellationRequested)
                await lifetime.CancelAsync();

            error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3),
                TestContext.Current.CancellationToken));
        }

        // Assert
        Assert.Equal(1, observations);
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    /// <summary>
    ///     The explicit registration name is the hosted checkpoint identity.
    /// </summary>
    [Fact]
    public async Task ShouldUseRegistrationNameAsCheckpointIdentityGivenHostedComponent()
    {
        const string workloadName = "chosen-by-the-host";
        const string expected = workloadName;

        // Arrange
        var id = Uuid.CreateVersion4();
        var store = new InMemoryEventStore();
        await store.AppendAsync(new EventStreamAddress("test", "projectors", id.ToString()),
            0, [Committed(new ValueChanged(7), id, 1)], TestContext.Current.CancellationToken);
        var target = new RecordingProjectionTarget();

        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(store);
        _ = services.AddFrameworkTests();
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        _ = services.AddPortia().AddTestProjector<TestProjector>(workloadName,
                TestProjector.Source, o => { o.PollInterval = TimeSpan.FromMilliseconds(10); }).AddWorkers()
            .UseSingleProcessWorkloads();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => target.Projection.Value == 7);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        var name = Assert.Single(target.Contexts.Select(context => context.Identity.ComponentName).Distinct());
        Assert.Equal(expected, name);
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.True(condition());
    }

    sealed class CountingWorkloadSnapshot(WorkloadIdentity[] items) : IReadOnlyCollection<WorkloadIdentity>
    {
        int _enumerationCount;

        public int Count => items.Length;
        public int EnumerationCount => Volatile.Read(ref _enumerationCount);

        public IEnumerator<WorkloadIdentity> GetEnumerator()
        {
            _ = Interlocked.Increment(ref _enumerationCount);
            return ((IEnumerable<WorkloadIdentity>)items).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    static T Committed<T>(T ev, Uuid aggregateId, ulong aggregateVersion)
        where T : DomainEvent
    {
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, aggregateVersion,
            DateTimeOffset.UtcNow));
        return ev;
    }
}
