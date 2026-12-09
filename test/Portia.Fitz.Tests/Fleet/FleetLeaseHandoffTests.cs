namespace Cntryl.Portia;

/// <summary>Exercises the lease scope during a fleet handoff.</summary>
public sealed class FleetLeaseHandoffTests
{
    /// <summary>Cooperative cleanup runs before relinquishing the lease.</summary>
    [Fact]
    public async Task ShouldKeepLeaseScopeActiveGivenCooperativePartitionCleanup()
    {
        // Arrange
        const string partition = "lease://portia/fleet/handoff";
        var leases = new ObservedLease();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = runner.RunAsync([partition], async (_, token) =>
        {
            using var registration = token.Register(() => stopping.TrySetResult());
            admitted.SetResult();
            await stopping.Task;
            await finish.Task;
        }, SingleWorkerMembership.Options(TimeSpan.FromSeconds(10)), lifetime.Token);
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        bool renewedDuringCleanup;

        try
        {
            await lifetime.CancelAsync();
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            renewedDuringCleanup = !leases.ScopeToken.IsCancellationRequested;
        }
        finally
        {
            finish.SetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.True(renewedDuringCleanup);
    }

    /// <summary>A dispatched grant can finish after revocation without starting work.</summary>
    [Fact]
    public async Task ShouldObserveGrantWithoutStartingWorkGivenRevocationDuringAcquisition()
    {
        // Arrange
        var grant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases = new ObservedLease(grant.Task);
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var calls = 0;
        var run = runner.RunAsync(["lease://portia/fleet/late"], (_, _) =>
        {
            _ = Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, SingleWorkerMembership.Options(TimeSpan.FromSeconds(10)), lifetime.Token);
        await leases.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        await lifetime.CancelAsync();
        var awaitingGrant = !leases.ScopeToken.IsCancellationRequested;
        grant.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.True(awaitingGrant);
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    /// <summary>A partition that cannot stop eventually forfeits its lease scope.</summary>
    [Fact]
    public async Task ShouldCancelLeaseScopeGivenPartitionCleanupTimesOut()
    {
        // Arrange
        var leases = new ObservedLease();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(10)) with
        {
            PartitionStopTimeout = TimeSpan.FromMilliseconds(100)
        };
        var run = runner.RunAsync(["lease://portia/fleet/stuck"], (_, _) =>
        {
            admitted.SetResult();
            return finish.Task;
        }, options, lifetime.Token);
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        bool scopeCancelled;

        try
        {
            await lifetime.CancelAsync();
            await Assert.ThrowsAsync<FleetPartitionTerminationTimeoutException>(() =>
                run.WaitAsync(TimeSpan.FromSeconds(5), ct));
            scopeCancelled = leases.ScopeToken.IsCancellationRequested;
        }
        finally
        {
            finish.SetResult();
        }

        // Assert
        Assert.True(scopeCancelled);
    }

    sealed class ObservedLease(Task? grant = null) : IPartitionLeaseCompetitor
    {
        internal CancellationToken ScopeToken { get; private set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WithLeaseAsync(
            string route,
            ulong ttlSecs,
            Func<CancellationToken, ValueTask> callback,
            LeaseExecutionOptions? options = null,
            CancellationToken ct = default
        )
        {
            ScopeToken = ct;
            Started.SetResult();

            if (grant is not null)
                await grant.WaitAsync(ct);

            await callback(ct);
        }
    }
}
