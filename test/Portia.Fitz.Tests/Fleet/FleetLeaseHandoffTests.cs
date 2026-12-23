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

    /// <summary>Work that outlives the stop timeout fails the runner, even when the client reports a normal stop.</summary>
    [Fact]
    public async Task ShouldReportTimeoutGivenMembershipReportsCancellation()
    {
        // Arrange
        const string partition = "lease://portia/fleet/stuck";
        var ct = TestContext.Current.CancellationToken;
        await using var membership = new MutableMembership("lease://portia/members/*", "worker");
        var runner = new FleetPartitionRunner(new ObservedLease(), membership);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = runner.RunAsync([partition], (_, _) =>
        {
            admitted.SetResult();
            return finish.Task;
        }, Options(TimeSpan.FromMilliseconds(100)), lifetime.Token);
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        await lifetime.CancelAsync();
        var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));
        finish.SetResult();

        // Assert
        Assert.Equal([partition], Assert.IsType<FleetPartitionTerminationTimeoutException>(error).Partitions);
    }

    /// <summary>
    ///     Work that keeps running after its lease is lost has the same time to stop as revoked work. Until
    ///     it stops, no other worker can be told apart from it.
    /// </summary>
    [Fact]
    public async Task ShouldFailRunnerGivenWorkIgnoresLostLease()
    {
        // Arrange
        const string partition = "lease://portia/fleet/stuck";
        var ct = TestContext.Current.CancellationToken;
        var leases = new LosableLease();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = runner.RunAsync([partition], (_, _) =>
        {
            _ = admitted.TrySetResult();
            return finish.Task;
        }, Options(TimeSpan.FromMilliseconds(100)), lifetime.Token);
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        await leases.LoseAsync();
        var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3), ct));
        finish.SetResult();
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.Equal([partition], Assert.IsType<FleetPartitionTerminationTimeoutException>(error).Partitions);
    }

    /// <summary>A partition whose work stopped after losing its lease runs again under a new one.</summary>
    [Fact]
    public async Task ShouldRunAgainGivenWorkStopsAfterLostLease()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var leases = new LosableLease();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var starts = new SemaphoreSlim(0);
        var run = runner.RunAsync(["lease://portia/fleet/lost"], async (_, token) =>
        {
            starts.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, Options(TimeSpan.FromSeconds(5)), lifetime.Token);
        await starts.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        await leases.LoseAsync();
        var restarted = await starts.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await lifetime.CancelAsync();
        var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.True(restarted);
        Assert.Null(error);
    }

    /// <summary>
    ///     The stop timeout measures work. A broker that is slow to confirm a release does not fail the
    ///     worker, because the work has stopped and the lease expires by itself.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldKeepRunningGivenWorkStoppedButReleaseUnconfirmed(bool shutdown)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var leases = new UnconfirmedRelease();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string[] partitions = ["lease://portia/fleet/released"];
        var run = runner.RunAsync(() => Volatile.Read(ref partitions), async (_, token) =>
        {
            admitted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, Options(TimeSpan.FromMilliseconds(100)), lifetime.Token);
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        if (!shutdown)
        {
            Volatile.Write(ref partitions, []);
            await leases.Aborted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await Task.Delay(100, ct);
        }

        var endedEarly = run.IsCompleted;
        await lifetime.CancelAsync();
        var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));
        var notAborted = await Record.ExceptionAsync(() => leases.Aborted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.False(endedEarly);
        Assert.Null(error);
        Assert.Null(notAborted);
    }

    /// <summary>A permanent failure ends the runner even when the broker never confirms that partition's release.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportPermanentFailureGivenReleaseUnconfirmed(bool shutdown)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var leases = new UnconfirmedRelease();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var terminal = new WorkloadFailureException(new WorkloadIdentity("test"), 1, new IOException("permanent failure"));
        string[] partitions = ["lease://portia/fleet/failed"];
        var run = runner.RunAsync(() => Volatile.Read(ref partitions), (_, _) => Task.FromException(terminal),
            Options(TimeSpan.FromMilliseconds(100)), lifetime.Token);
        await leases.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        if (shutdown)
            await lifetime.CancelAsync();
        else
            Volatile.Write(ref partitions, []);

        var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.Same(terminal, error);
    }

    /// <summary>Work learns whether its partition was taken from it, because only then may another worker already run it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportOwnershipLostOnlyGivenLeaseLost(bool lost)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var leases = new LosableLease();
        var runner = new FleetPartitionRunner(leases, new SingleWorkerMembership());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = runner.RunOwnedAsync(() => ["lease://portia/fleet/owned"], async (_, ownership) =>
        {
            admitted.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ownership.Stopping);
            }
            finally
            {
                stopped.TrySetResult(ownership.Lost.IsCancellationRequested);
            }
        }, Options(TimeSpan.FromSeconds(5)), lifetime.Token);
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        await (lost ? leases.LoseAsync() : lifetime.CancelAsync());
        var reported = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await lifetime.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.Equal(lost, reported);
    }

    static FleetRunOptions Options(TimeSpan stopTimeout) => SingleWorkerMembership.Options(TimeSpan.FromSeconds(10)) with
    {
        WorkerId = "worker",
        PartitionStopTimeout = stopTimeout,
        ReconciliationInterval = TimeSpan.FromMilliseconds(10)
    };

    /// <summary>Holds each lease until the test loses it.</summary>
    sealed class LosableLease : IPartitionLeaseCompetitor
    {
        CancellationTokenSource? _lost;

        internal Task LoseAsync() => _lost!.CancelAsync();

        public async Task WithLeaseAsync(
            string route,
            ulong ttlSecs,
            Func<CancellationToken, ValueTask> callback,
            LeaseExecutionOptions? options = null,
            CancellationToken ct = default
        )
        {
            using var lost = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _lost = lost;

            try
            {
                await callback(lost.Token);
            }
            catch (OperationCanceledException) when (lost.IsCancellationRequested)
            {
            }

            if (lost.IsCancellationRequested && !ct.IsCancellationRequested)
                throw new LeaseException("Lease ownership was lost", "LEASE_LOST");
        }
    }

    /// <summary>Waits for a release that never completes until the caller gives up on the lease.</summary>
    sealed class UnconfirmedRelease : IPartitionLeaseCompetitor
    {
        internal TaskCompletionSource Aborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WithLeaseAsync(
            string route,
            ulong ttlSecs,
            Func<CancellationToken, ValueTask> callback,
            LeaseExecutionOptions? options = null,
            CancellationToken ct = default
        )
        {
            _ = await Record.ExceptionAsync(() => callback(ct).AsTask());
            _ = Finished.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                _ = Aborted.TrySetResult();
            }
        }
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
