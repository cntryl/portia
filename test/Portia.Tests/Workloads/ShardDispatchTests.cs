namespace Cntryl.Portia;

/// <summary>Checks scheduling within one held shard.</summary>
public sealed class ShardDispatchTests
{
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
                    _ = ran.TrySetResult(entered.Task.IsCompletedSuccessfully);
                }

                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }, static () => ValueTask.CompletedTask);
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
            _ = await clock.WaitForDelayAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Offer the burst inside one hot pass so the cold key always exceeds inbox capacity.
            signals[hot]();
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
            return new ShardDispatch.Assignment((woken, token) =>
            {
                if (identity == hot && ++hotPasses == 2)
                {
                    foreach (var key in keys)
                        signals[key]();
                }

                if (identity == cold && ++coldPasses == 2 && !woken)
                    _ = coldScanned.TrySetResult(hotPasses);

                return ValueTask.FromResult(new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan, WakeOnCommit: true));
            }, static () => ValueTask.CompletedTask);
        }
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
            }, () =>
            {
                if (identity == tenant)
                    disposed = revoked.Task.IsCompletedSuccessfully;

                return ValueTask.CompletedTask;
            });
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
            await clock.WaitForDelayAsync(lifetime.Token).WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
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
            }, static () => ValueTask.CompletedTask);
        }
    }
}
