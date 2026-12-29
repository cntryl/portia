using System.Threading.Channels;
using System.Threading.Tasks.Sources;

namespace Cntryl.Portia;

/// <summary>Checks scheduling within one held shard.</summary>
public sealed class ShardDispatchTests
{
    /// <summary>A wait that ends before its deadline makes an idle shard spin until the clock catches up.</summary>
    [Fact]
    public async Task ShouldWaitPastTheDeadlineGivenAFractionOfAMillisecond()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var clock = new ManualTestClock();
        var interval = TimeSpan.FromMilliseconds(10.5);
        var membership = new WorkloadPartition([], static _ => false);
        var dispatcher = new ShardDispatch(new PassGate(1), clock, interval);

        // Act
        var run = dispatcher.RunAsync(() => membership, static (_, _, _) => null, lifetime.Token);
        var wait = await clock.WaitForDelayAsync(lifetime.Token);
        await lifetime.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.InRange(wait, interval, interval + TimeSpan.FromMilliseconds(1));
    }

    /// <summary>Synchronous application work must not prevent its shard from reconciling membership.</summary>
    [Fact]
    public async Task ShouldReconcileGivenASynchronousPassThatWaitsForRevocation()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = lifetime.Token;
        using var release = new ManualResetEventSlim();
        var identity = new WorkloadIdentity("work", new TenantId("removed"));
        WorkloadPartition membership = new([identity], key => key == identity);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new ShardDispatch(new PassGate(1), TimeProvider.System, TimeSpan.FromMilliseconds(10));

        // Act
        var run = Task.Run(() => dispatcher.RunAsync(() => Volatile.Read(ref membership),
            (_, _, _) => new ShardDispatch.Assignment((_, token) =>
            {
                _ = started.TrySetResult();

                try
                {
                    release.Wait(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    _ = revoked.TrySetResult();
                }

                return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan));
            }, static _ => ValueTask.CompletedTask), ct), CancellationToken.None);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Volatile.Write(ref membership, new WorkloadPartition([], static _ => false));
            await revoked.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        finally
        {
            release.Set();
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.True(revoked.Task.IsCompletedSuccessfully);
    }

    /// <summary>Idle workload cleanup can block before yielding without holding up the shard.</summary>
    [Fact]
    public async Task ShouldRunPeerGivenRemovedCleanupBlocksSynchronously()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var release = new ManualResetEventSlim();
        var clock = new ManualTestClock();
        var interval = TimeSpan.FromMinutes(1);
        var removed = new WorkloadIdentity("removed");
        var peer = new WorkloadIdentity("peer");
        var membership = new WorkloadPartition([removed], key => key == removed);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = new ShardDispatch(new PassGate(1), clock, interval).RunAsync(
            () => Volatile.Read(ref membership), (key, _, _) => new ShardDispatch.Assignment((_, _) =>
            {
                _ = (key == removed ? idle : ran).TrySetResult();
                return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan));
            }, saveTime =>
            {
                if (key == removed)
                {
                    _ = cleaning.TrySetResult();
                    release.Wait(ct);
                }

                return ValueTask.CompletedTask;
            }), stop.Token);
        await idle.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        _ = await clock.WaitForDelayAsync(ct);

        // Act
        Volatile.Write(ref membership, new WorkloadPartition([peer], key => key == peer));
        var reconcile = Task.Run(() => clock.Advance(interval), CancellationToken.None);
        Exception? blocked;

        try
        {
            await cleaning.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            blocked = await Record.ExceptionAsync(() => ran.Task.WaitAsync(TimeSpan.FromSeconds(1), ct));
        }
        finally
        {
            release.Set();
            await reconcile.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.Null(blocked);
    }

    /// <summary>
    ///     Each projector can wait for a last save when it ends. They share one amount of time, because limits
    ///     that add up can outlast the time a shard has to stop, and that ends the whole worker.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldShareTheSaveTimeGivenManySlowEnds(bool removed)
    {
        // Arrange
        const int Workloads = 8;
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var interval = TimeSpan.FromMinutes(1);
        var identities = Enumerable.Range(0, Workloads).Select(index => new WorkloadIdentity($"projector-{index}")).ToHashSet();
        var membership = new WorkloadPartition([.. identities], identities.Contains);
        using var idle = new CountdownEvent(Workloads);
        using var ended = new CountdownEvent(Workloads);
        var offered = new List<double>();
        Action? wakeDriver = null;
        var run = new ShardDispatch(new PassGate(Workloads), clock, interval).RunAsync(() => Volatile.Read(ref membership),
            (_, wake, _) =>
            {
                wakeDriver = wake;
                return new ShardDispatch.Assignment((_, _) =>
                {
                    _ = idle.Signal();
                    return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan));
                }, saveTime =>
                {
                    offered.Add(saveTime.TotalSeconds);
                    clock.Advance(TimeSpan.FromSeconds(Math.Min(2, saveTime.TotalSeconds)));
                    _ = ended.Signal();
                    return ValueTask.CompletedTask;
                });
            }, lifetime.Token);
        Assert.True(await Task.Run(() => idle.Wait(TimeSpan.FromSeconds(5), ct), ct));

        // Act
        if (removed)
        {
            Volatile.Write(ref membership, new WorkloadPartition([], static _ => false));
            clock.Advance(interval);
            wakeDriver!();
            Assert.True(await Task.Run(() => ended.Wait(TimeSpan.FromSeconds(5), ct), ct));
        }

        await lifetime.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.Equal([10, 8, 6, 4, 2, 0, 0, 0], offered);
    }

    /// <summary>Time that one membership change used up is available again for the next one, and for the stop.</summary>
    [Fact]
    public async Task ShouldRestoreTheSaveTimeGivenALaterChange()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var interval = TimeSpan.FromMinutes(1);
        WorkloadIdentity[] identities = [new("first"), new("second"), new("third")];
        var membership = Partition(identities);
        using var idle = new CountdownEvent(identities.Length);
        var offered = Channel.CreateUnbounded<double>();
        var seen = new List<double>();
        Action? wakeDriver = null;
        var run = new ShardDispatch(new PassGate(identities.Length), clock, interval).RunAsync(
            () => Volatile.Read(ref membership), (_, wake, _) =>
            {
                wakeDriver = wake;
                return new ShardDispatch.Assignment((_, _) =>
                {
                    _ = idle.Signal();
                    return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan));
                }, saveTime =>
                {
                    clock.Advance(saveTime);
                    _ = offered.Writer.TryWrite(saveTime.TotalSeconds);
                    return ValueTask.CompletedTask;
                });
            }, lifetime.Token);
        Assert.True(await Task.Run(() => idle.Wait(TimeSpan.FromSeconds(5), ct), ct));

        // Act
        for (var gone = 1; gone < identities.Length; gone++)
        {
            Volatile.Write(ref membership, Partition(identities[gone..]));
            clock.Advance(interval);
            wakeDriver!();
            seen.Add(await offered.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        await lifetime.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        seen.Add(await offered.Reader.ReadAsync(ct));

        // Assert
        Assert.Equal([10, 10, 10], seen);

        static WorkloadPartition Partition(params WorkloadIdentity[] keys) => new(keys, keys.Contains);
    }

    /// <summary>
    ///     A stop can arrive while a membership change is still ending projectors. The ones left then share the
    ///     stop's save time with every other projector, so a stop never waits for two full amounts.
    /// </summary>
    /// <param name="running">Whether the removed projectors were still running a pass.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldShareOneSaveTimeGivenAStopDuringAChange(bool running)
    {
        // Arrange
        const int Removed = 8;
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var interval = TimeSpan.FromMinutes(1);
        WorkloadIdentity[] gone = [.. Enumerable.Range(0, Removed).Select(index => new WorkloadIdentity($"gone-{index}"))];
        WorkloadIdentity[] kept = [.. Enumerable.Range(0, Removed).Select(index => new WorkloadIdentity($"kept-{index}"))];
        WorkloadIdentity[] all = [.. gone, .. kept];
        var membership = new WorkloadPartition(all, all.Contains);
        using var started = new CountdownEvent(all.Length);
        using var revoked = new CountdownEvent(Removed);
        var stoppedAt = 0L;
        Action? wakeDriver = null;
        var run = new ShardDispatch(new PassGate(all.Length), clock, interval).RunAsync(() => Volatile.Read(ref membership),
            (identity, wake, ownership) =>
            {
                wakeDriver = wake;
                return new ShardDispatch.Assignment(async (woken, token) =>
                {
                    _ = started.Signal();

                    if (running && gone.Contains(identity))
                    {
                        _ = await Record.ExceptionAsync(() => Task.Delay(Timeout.InfiniteTimeSpan, token));
                        _ = revoked.Signal();
                    }

                    return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
                }, async saveTime =>
                {
                    if (!lifetime.IsCancellationRequested)
                    {
                        if (running)
                            _ = await Task.Run(() => revoked.Wait(TimeSpan.FromSeconds(5), ct), ct);

                        stoppedAt = clock.GetTimestamp();
                        await lifetime.CancelAsync();
                    }

                    clock.Advance(TimeSpan.FromSeconds(Math.Min(2, saveTime.TotalSeconds)));
                });
            }, lifetime.Token);
        Assert.True(await Task.Run(() => started.Wait(TimeSpan.FromSeconds(5), ct), ct));

        // Act
        Volatile.Write(ref membership, new WorkloadPartition(kept, kept.Contains));
        clock.Advance(interval);
        wakeDriver!();
        await run.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Assert: the save that was already running, then one full amount.
        Assert.Equal(TimeSpan.FromSeconds(2 + 10), clock.GetElapsedTime(stoppedAt));
    }

    /// <summary>
    ///     A worker recognizes a fatal failure by its type, so a stop during a membership change must not wrap it.
    /// </summary>
    /// <param name="running">Whether the other removed projectors were still running a pass.</param>
    /// <param name="removed">Whether the projector that failed was removed too, with one that the stop cancels.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ShouldReportTheFailureItselfGivenAStopDuringAChange(bool running, bool removed)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var interval = TimeSpan.FromMinutes(1);
        var failure = new IOException("Fatal");
        var fails = new WorkloadIdentity("fails");
        var cancelled = new WorkloadIdentity("cancelled");
        WorkloadIdentity[] gone = [.. Enumerable.Range(0, 4).Select(index => new WorkloadIdentity($"gone-{index}"))];
        WorkloadIdentity[] all = [.. gone, cancelled, fails];
        WorkloadIdentity[] kept = removed ? [] : [cancelled, fails];
        var membership = new WorkloadPartition(all, all.Contains);
        using var started = new CountdownEvent(all.Length);
        using var revoked = new CountdownEvent(gone.Length);

        var failing = new PendingPass(started);
        var cancelling = new PendingPass(started);
        Action? wakeDriver = null;
        var run = new ShardDispatch(new PassGate(all.Length), clock, interval).RunAsync(() => Volatile.Read(ref membership),
            (identity, wake, ownership) =>
            {
                wakeDriver = wake;
                return new ShardDispatch.Assignment((woken, token) => identity.Equals(fails) ? failing.Run()
                    : identity.Equals(cancelled) ? cancelling.Run()
                    : FinishAsync(token), async saveTime =>
                {
                    if (lifetime.IsCancellationRequested)
                        return;

                    if (running)
                        _ = await Task.Run(() => revoked.Wait(TimeSpan.FromSeconds(5), ct), ct).ConfigureAwait(false);

                    failing.Fail(failure);
                    await lifetime.CancelAsync();
                    cancelling.Fail(new OperationCanceledException(lifetime.Token));
                });
            }, lifetime.Token);
        Assert.True(await Task.Run(() => started.Wait(TimeSpan.FromSeconds(5), ct), ct));

        // Act
        Volatile.Write(ref membership, new WorkloadPartition(kept, kept.Contains));
        clock.Advance(interval);
        wakeDriver!();
        var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(10), ct));

        // Assert
        Assert.Same(failure, error);

        async ValueTask<ShardDispatch.Schedule> FinishAsync(CancellationToken token)
        {
            _ = started.Signal();

            if (running)
            {
                _ = await Record.ExceptionAsync(() => Task.Delay(Timeout.InfiniteTimeSpan, token));
                _ = revoked.Signal();
            }

            return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A save that fails has still used up its part of the time.</summary>
    [Fact]
    public async Task ShouldUseUpTheSaveTimeGivenFailedEnds()
    {
        // Arrange
        const int Workloads = 7;
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        WorkloadIdentity[] identities = [.. Enumerable.Range(0, Workloads).Select(index => new WorkloadIdentity($"projector-{index}"))];
        var membership = new WorkloadPartition(identities, identities.Contains);
        using var idle = new CountdownEvent(Workloads);
        var offered = new List<double>();
        var run = new ShardDispatch(new PassGate(Workloads), clock, TimeSpan.FromMinutes(1)).RunAsync(() => membership,
            (_, _, _) => new ShardDispatch.Assignment((_, _) =>
            {
                _ = idle.Signal();
                return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan));
            }, saveTime =>
            {
                offered.Add(saveTime.TotalSeconds);
                clock.Advance(TimeSpan.FromSeconds(Math.Min(2, saveTime.TotalSeconds)));
                return ValueTask.FromException(new IOException("Store unavailable"));
            }), lifetime.Token);
        Assert.True(await Task.Run(() => idle.Wait(TimeSpan.FromSeconds(5), ct), ct));

        // Act
        await lifetime.CancelAsync();
        var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.Equal([10, 8, 6, 4, 2, 0, 0], offered);
        Assert.Equal(Workloads, Assert.IsType<AggregateException>(error).InnerExceptions.Count);
    }

    /// <summary>A pass that is slow to finish must not use up the time that the others have for saving.</summary>
    [Fact]
    public async Task ShouldKeepTheSaveTimeGivenASlowRunningPass()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        WorkloadIdentity[] identities = [new("slow"), new("idle")];
        var membership = new WorkloadPartition(identities, identities.Contains);
        using var started = new CountdownEvent(identities.Length);
        var offered = new List<double>();
        var run = new ShardDispatch(new PassGate(identities.Length), clock, TimeSpan.FromMinutes(1)).RunAsync(() => membership,
            (identity, wake, ownership) => new ShardDispatch.Assignment(async (woken, token) =>
            {
                _ = started.Signal();

                if (identity.Name == "slow")
                {
                    _ = await Record.ExceptionAsync(() => Task.Delay(Timeout.InfiniteTimeSpan, token));

                    // Lets the dispatcher start waiting for this pass before the time goes by.
                    await Task.Delay(100, CancellationToken.None);
                    clock.Advance(TimeSpan.FromSeconds(8));
                }

                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }, saveTime =>
            {
                offered.Add(saveTime.TotalSeconds);
                return ValueTask.CompletedTask;
            }), lifetime.Token);
        Assert.True(await Task.Run(() => started.Wait(TimeSpan.FromSeconds(5), ct), ct));

        // Act
        await lifetime.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.Equal([10, 10], offered);
    }

    /// <summary>
    ///     A subscription reports each commit once. One that arrives after the pass read its source must start
    ///     another pass, because nothing else will until the backstop.
    /// </summary>
    [Fact]
    public async Task ShouldRunAgainGivenACommitDuringThePass()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var identity = new WorkloadIdentity("reactor");
        var membership = new WorkloadPartition([identity], identity.Equals);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var again = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? commit = null;
        var passes = 0;
        var run = new ShardDispatch(new PassGate(1), TimeProvider.System, TimeSpan.FromMinutes(1)).RunAsync(
            () => membership, (_, wake, _) =>
            {
                commit = wake;
                return new ShardDispatch.Assignment(async (woken, passToken) =>
                {
                    passToken.ThrowIfCancellationRequested();

                    if (Interlocked.Increment(ref passes) == 1)
                    {
                        _ = reading.TrySetResult();
                        await finish.Task;
                    }
                    else
                    {
                        _ = again.TrySetResult(woken);
                    }

                    return new ShardDispatch.Schedule(TimeSpan.FromMinutes(1), WakeOnCommit: true);
                }, static _ => ValueTask.CompletedTask);
            }, lifetime.Token);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        commit!();
        _ = finish.TrySetResult();
        var error = await Record.ExceptionAsync(() => again.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
        await lifetime.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.Null(error);
        Assert.True(await again.Task);
        Assert.Equal(2, passes);
    }

    /// <summary>A reappearing key has to wait for the revoked assignment to finish cleanup.</summary>
    [Fact]
    public async Task ShouldWaitForCleanupGivenTenantRejoiningItsShard()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = lifetime.Token;
        var identity = new WorkloadIdentity("work", new TenantId("tenant"));
        var initial = new WorkloadPartition([identity], key => key == identity);
        var departed = new WorkloadPartition([], static _ => false);
        var rejoined = new WorkloadPartition([identity], key => key == identity);
        var membership = initial;
        var started = Signal();
        var revoked = Signal();
        var allowCleanup = Signal();
        var observedRejoin = Signal();
        var restarted = Signal();
        var assignments = 0;
        var cleaned = 0;
        var dispatcher = new ShardDispatch(new PassGate(2), TimeProvider.System, TimeSpan.FromMilliseconds(10));

        // Act
        var run = dispatcher.RunAsync(Snapshot, Create, ct);
        int whileCleaning;

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Volatile.Write(ref membership, departed);
            await revoked.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Volatile.Write(ref membership, rejoined);
            await observedRejoin.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            whileCleaning = Volatile.Read(ref assignments);
            _ = allowCleanup.TrySetResult();
            await restarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            _ = allowCleanup.TrySetResult();
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(1, whileCleaning);
        Assert.Equal(2, assignments);
        Assert.Equal(2, cleaned);

        WorkloadPartition Snapshot()
        {
            var current = Volatile.Read(ref membership);

            if (ReferenceEquals(current, rejoined))
                _ = observedRejoin.TrySetResult();

            return current;
        }

        ShardDispatch.Assignment Create(WorkloadIdentity key, Action wake, CancellationToken ownership)
        {
            var first = Interlocked.Increment(ref assignments) == 1;
            return new ShardDispatch.Assignment(async (_, token) =>
            {
                if (first)
                {
                    _ = started.TrySetResult();

                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    finally
                    {
                        _ = revoked.TrySetResult();
                        await allowCleanup.Task;
                    }
                }
                else if (Volatile.Read(ref cleaned) == 1)
                {
                    _ = restarted.TrySetResult();
                }

                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }, saveTime =>
            {
                _ = Interlocked.Increment(ref cleaned);
                return ValueTask.CompletedTask;
            });
        }

        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A coordinator can supply a membership test without materializing its keys.</summary>
    [Fact]
    public void ShouldCheckMembershipGivenALazyPartitionSnapshot()
    {
        // Arrange
        var owned = new WorkloadIdentity("owned");
        var other = new WorkloadIdentity("other");
        var enumerated = false;

        // Act
        var partition = new WorkloadPartition(Keys(), key => key == owned);
        var matches = partition.Contains(owned);
        var excludes = !partition.Contains(other);

        // Assert
        Assert.True(matches);
        Assert.True(excludes);
        Assert.False(enumerated);
        Assert.Equal(owned, Assert.Single(partition.Keys));
        Assert.True(enumerated);

        IEnumerable<WorkloadIdentity> Keys()
        {
            enumerated = true;
            yield return owned;
        }
    }

    /// <summary>One slow processor can use a slot while a peer uses a second slot in the same shard.</summary>
    [Fact]
    public async Task ShouldRunPeerGivenASecondDispatchSlotAndAnActivePass()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = lifetime.Token;
        var gate = new PassGate(2);
        var slow = new WorkloadIdentity("slow");
        var peer = new WorkloadIdentity("peer");
        WorkloadPartition membership = new([slow, peer], key => key == slow || key == peer);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new ShardDispatch(gate, TimeProvider.System, TimeSpan.FromSeconds(1));

        // Act
        var run = dispatcher.RunAsync(() => membership, Create, ct);
        bool overlapping;

        try
        {
            overlapping = await ran.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.True(overlapping);

        ShardDispatch.Assignment Create(WorkloadIdentity identity, Action wake, CancellationToken ownership) =>
            new(async (_, token) =>
            {
                if (identity == slow)
                {
                    _ = entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                else
                {
                    await entered.Task.WaitAsync(token);
                    _ = ran.TrySetResult(entered.Task.IsCompletedSuccessfully);
                }

                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }, static _ => ValueTask.CompletedTask);
    }

    /// <summary>A notification dropped from the bounded inbox still reaches a durable pass.</summary>
    [Fact]
    public async Task ShouldScanColdWorkGivenOverflowAndRepeatedHotWakeups()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = lifetime.Token;
        var clock = new ManualTestClock();
        var keys = Enumerable.Range(0, 258).Select(index => new WorkloadIdentity($"work-{index}")).ToArray();
        var hot = keys[0];
        var cold = keys[^1];
        WorkloadPartition membership = new(keys, keys.Contains);
        var signals = new Dictionary<WorkloadIdentity, Action>();
        var coldScanned = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new ShardDispatch(new PassGate(1), clock, TimeSpan.FromSeconds(1));
        var hotPasses = 0;
        var coldPasses = 0;

        // Act
        var run = dispatcher.RunAsync(() => membership, Create, ct);
        int hotBeforeCold;

        try
        {
            hotBeforeCold = await coldScanned.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.InRange(hotBeforeCold, 2, 9);
        Assert.Equal(2, coldPasses);

        ShardDispatch.Assignment Create(WorkloadIdentity identity, Action wake, CancellationToken ownership)
        {
            signals.Add(identity, wake);

            // Creation runs on the driver, so it cannot drain the inbox halfway through this burst.
            if (identity == cold)
            {
                signals[hot]();

                foreach (var key in keys)
                    signals[key]();
            }

            return new ShardDispatch.Assignment((woken, token) =>
            {
                if (identity == hot)
                    hotPasses++;

                if (identity == cold && ++coldPasses == 2)
                    _ = coldScanned.TrySetResult(hotPasses);

                return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan, WakeOnCommit: true));
            }, static _ => ValueTask.CompletedTask);
        }
    }

    /// <summary>Setting the wall clock back must not stop a shard from polling or from following its membership.</summary>
    [Fact]
    public async Task ShouldKeepPollingAndReconcilingGivenClockSetBack()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = lifetime.Token;
        var clock = new ManualTestClock();
        var retained = new WorkloadIdentity("work", new TenantId("retained"));
        var added = new WorkloadIdentity("work", new TenantId("added"));
        WorkloadPartition membership = new([retained], key => key == retained);
        var passes = new SemaphoreSlim(0);
        var addedRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new ShardDispatch(new PassGate(2), clock, TimeSpan.FromSeconds(1));
        var run = dispatcher.RunAsync(() => Volatile.Read(ref membership), (identity, _, _) => new((_, _) =>
        {
            _ = identity == added ? addedRan.TrySetResult() : passes.Release() >= 0;
            return ValueTask.FromResult(new ShardDispatch.Schedule(TimeSpan.FromSeconds(1)));
        }, static _ => ValueTask.CompletedTask), ct);
        await passes.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        clock.SetBack(TimeSpan.FromMinutes(1));
        Volatile.Write(ref membership, new WorkloadPartition([retained, added], key => key == retained || key == added));
        var polled = false;
        var began = TimeProvider.System.GetTimestamp();

        // Simulated seconds pass much faster than a busy thread pool can start a pass, so give up on real time.
        while (!(polled && addedRan.Task.IsCompleted) && TimeProvider.System.GetElapsedTime(began) < TimeSpan.FromSeconds(3))
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            polled |= await passes.WaitAsync(TimeSpan.FromMilliseconds(20), ct);
        }

        var followed = addedRan.Task.IsCompleted;
        await lifetime.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(polled);
        Assert.True(followed);
    }

    /// <summary>Reconciliation cancels active work and waits for cleanup before reassigning its key.</summary>
    [Fact]
    public async Task ShouldCancelAnActivePassGivenTenantRemoval()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = lifetime.Token;
        var clock = new ManualTestClock();
        var tenant = new WorkloadIdentity("work", new TenantId("removed"));
        var peer = new WorkloadIdentity("work", new TenantId("retained"));
        WorkloadPartition membership = new([tenant], key => key == tenant);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = false;
        var dispatcher = new ShardDispatch(new PassGate(1), clock, TimeSpan.FromSeconds(1));

        // Act
        var run = dispatcher.RunAsync(() => Volatile.Read(ref membership), Create, ct);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Volatile.Write(ref membership, new WorkloadPartition([peer], key => key == peer));
            clock.Advance(TimeSpan.FromSeconds(1));
            await peerRan.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.True(revoked.Task.IsCompletedSuccessfully);
        Assert.True(disposed);

        ShardDispatch.Assignment Create(WorkloadIdentity identity, Action wake, CancellationToken ownership) =>
            new(async (_, token) =>
            {
                if (identity == peer)
                {
                    _ = peerRan.TrySetResult();
                    return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
                }

                _ = entered.TrySetResult();

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                finally
                {
                    _ = revoked.TrySetResult();
                }

                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }, saveTime =>
            {
                if (identity == tenant)
                    disposed = revoked.Task.IsCompletedSuccessfully;

                return ValueTask.CompletedTask;
            });
    }

    /// <summary>A revoked pass keeps its failure even if its cancellation callback and cleanup also fail.</summary>
    [Fact]
    public async Task ShouldPreservePassFailureGivenRevokedCancellationAndCleanupAlsoFail()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var removed = new WorkloadIdentity("work", new TenantId("removed"));
        var membership = new WorkloadPartition([removed], key => key == removed);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new InvalidProgramException("The pass failed.");
        var callbackFailure = new InvalidOperationException("The cancellation callback failed.");
        var cleanupFailure = new IOException("The workload cleanup failed.");
        var dispatcher = new ShardDispatch(new PassGate(1), clock, TimeSpan.FromSeconds(1));

        // Act
        var running = dispatcher.RunAsync(() => Volatile.Read(ref membership), (_, _, _) =>
            new ShardDispatch.Assignment(FailAfterRevocationAsync, _ => ValueTask.FromException(cleanupFailure)),
            lifetime.Token);
        Exception? observed;

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Volatile.Write(ref membership, new WorkloadPartition([], static _ => false));
            clock.Advance(TimeSpan.FromSeconds(1));
            await canceling.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            release.TrySetResult();
            observed = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            release.TrySetResult();
            await lifetime.CancelAsync();
        }

        // Assert
        Assert.Same(primary, observed);
        var secondary = Assert.IsType<AggregateException>(ProcessorFailureException.RecordedCleanup(primary))
            .Flatten().InnerExceptions;
        Assert.Contains(callbackFailure, secondary);
        Assert.Contains(cleanupFailure, secondary);

        async ValueTask<ShardDispatch.Schedule> FailAfterRevocationAsync(bool woken, CancellationToken stop)
        {
            using var callback = stop.Register(() =>
            {
                canceling.TrySetResult();
                throw callbackFailure;
            });
            started.TrySetResult();
            await release.Task;
            throw primary;
        }
    }

    /// <summary>A suspended workload runs again only when its key is assigned again.</summary>
    [Fact]
    public async Task ShouldStaySuspendedUntilReassignmentGivenWakeupsAndRescans()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = lifetime.Token;
        var suspended = new WorkloadIdentity("suspended");
        var peer = new WorkloadIdentity("peer");
        var both = Partition(suspended, peer);
        var membership = both;
        var wakeups = new Dictionary<WorkloadIdentity, Action>();
        var assignments = 0;
        var suspendedRuns = 0;
        var peerRuns = 0;
        var ended = 0;
        var dispatcher = new ShardDispatch(new PassGate(1), TimeProvider.System, TimeSpan.FromMilliseconds(5));

        // Act
        var run = dispatcher.RunAsync(() => Volatile.Read(ref membership), Create, ct);
        int whileSuspended;

        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref suspendedRuns) == 1 && Volatile.Read(ref peerRuns) >= 1);

            // Each round wakes both keys and publishes a new snapshot, which rescans every key.
            for (var round = 0; round < 10; round++)
            {
                var observed = Volatile.Read(ref peerRuns);
                wakeups[suspended]();
                Volatile.Write(ref membership, Partition(suspended, peer));
                wakeups[peer]();
                await WaitUntilAsync(() => Volatile.Read(ref peerRuns) > observed);
            }

            whileSuspended = Volatile.Read(ref suspendedRuns);
            Volatile.Write(ref membership, Partition(peer));
            await WaitUntilAsync(() => Volatile.Read(ref ended) == 1);
            Volatile.Write(ref membership, both);
            await WaitUntilAsync(() => Volatile.Read(ref suspendedRuns) > whileSuspended);
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(1, whileSuspended);
        Assert.Equal(2, suspendedRuns);
        Assert.Equal(2, assignments);

        static WorkloadPartition Partition(params WorkloadIdentity[] keys) => new(keys, keys.Contains);

        async Task WaitUntilAsync(Func<bool> condition)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));

            while (!condition())
                await Task.Delay(1, deadline.Token);
        }

        ShardDispatch.Assignment Create(WorkloadIdentity identity, Action wake, CancellationToken ownership)
        {
            wakeups[identity] = wake;

            if (identity == peer)
            {
                return new ShardDispatch.Assignment((_, _) =>
                {
                    _ = Interlocked.Increment(ref peerRuns);
                    return ValueTask.FromResult(new ShardDispatch.Schedule(TimeSpan.FromMinutes(1), WakeOnCommit: true));
                }, static _ => ValueTask.CompletedTask);
            }

            _ = Interlocked.Increment(ref assignments);
            return new ShardDispatch.Assignment((_, _) =>
            {
                _ = Interlocked.Increment(ref suspendedRuns);
                return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan));
            }, saveTime =>
            {
                _ = Interlocked.Increment(ref ended);
                return ValueTask.CompletedTask;
            });
        }
    }

    /// <summary>A delayed workload releases the dispatcher and resumes with the same assignment.</summary>
    [Fact]
    public async Task ShouldProgressPeerGivenAWorkloadRetry()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var clock = new ManualTestClock();
        var first = new WorkloadIdentity("first");
        var peer = new WorkloadIdentity("peer");
        WorkloadPartition membership = new([first, peer], key => key == first || key == peer);
        var attempts = new List<WorkloadIdentity>();
        var assignments = 0;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new ShardDispatch(new PassGate(1), clock, TimeSpan.FromSeconds(10));

        // Act
        var run = dispatcher.RunAsync(() => membership, Create, lifetime.Token);

        try
        {
            while (await clock.WaitForDelayAsync(lifetime.Token).WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token)
                   != TimeSpan.FromSeconds(5))
            {
                // The driver can also schedule membership reconciliation while a pass is active.
            }

            clock.Advance(TimeSpan.FromSeconds(5));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
        }
        finally
        {
            await lifetime.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal([first, peer, first], attempts);
        Assert.Equal(2, assignments);

        ShardDispatch.Assignment Create(WorkloadIdentity identity, Action wake, CancellationToken ct)
        {
            assignments++;
            return new ShardDispatch.Assignment((_, _) =>
            {
                attempts.Add(identity);

                if (attempts.Count == 3)
                    _ = completed.TrySetResult();

                return ValueTask.FromResult(attempts.Count == 1
                    ? new ShardDispatch.Schedule(TimeSpan.FromSeconds(5))
                    : new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan));
            }, static _ => ValueTask.CompletedTask);
        }
    }

    // Counts as started once the dispatcher waits for it. Failing it then completes the dispatcher's pass before
    // Fail returns, so a test controls what the dispatcher finds next.
    sealed class PendingPass(CountdownEvent started) : IValueTaskSource<ShardDispatch.Schedule>
    {
        ManualResetValueTaskSourceCore<ShardDispatch.Schedule> _core;

        public ValueTask<ShardDispatch.Schedule> Run() => new(this, _core.Version);

        public void Fail(Exception failure) => _core.SetException(failure);

        public ShardDispatch.Schedule GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            _ = started.Signal();
        }
    }
}
