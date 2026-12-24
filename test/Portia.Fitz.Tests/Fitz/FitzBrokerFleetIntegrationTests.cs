namespace Cntryl.Portia;

/// <summary>
///     Verifies renewable partition leases and disconnect handoff against Compose, with singleton
///     membership fixtures. Public FleetBrokerTests separately verify real membership scale-out and TTL expiry.
/// </summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzBrokerFleetIntegrationTests(FitzBrokerFixture broker)
{
    readonly FitzBrokerFixture _broker = broker;

    /// <summary>A lost release leaves the lease at the broker. A retry must wait for a new grant before running work.</summary>
    [Fact]
    public async Task ShouldExcludeOtherSessionGivenFailedReleaseAndRetry()
    {
        // Arrange
        const int release = 402;
        var ct = TestContext.Current.CancellationToken;
        var route = $"lease://portia-integration/fleet/release-{Uuid.CreateVersion4()}";
        await using var peer = await _broker.CreateClientAsync();
        var dropped = 0;
        var blockRelease = true;
        await using var client = new FitzClient(peer.Config with
        {
            Timeout = TimeSpan.FromSeconds(1),
            TransportFactory = config => new RecordingTransport(
                TransportResolver.Resolve(config with { TransportFactory = null }), _ => { },
                operation => operation == release && Volatile.Read(ref blockRelease) && Interlocked.Increment(ref dropped) > 0)
        });
        await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(5)), ct);
        var worker = new FitzPartitionLeaseCompetitor(client.Lease);
        var competitor = new FitzPartitionLeaseCompetitor(peer.Lease);
        var failure = await Record.ExceptionAsync(() => worker.WithLeaseAsync(route, 6, _ => ValueTask.CompletedTask, ct: ct));
        Volatile.Write(ref blockRelease, false);
        var original = (await peer.Lease.ListAsync(route, ct: ct)).Items.Single();
        var observed = System.Diagnostics.Stopwatch.StartNew();
        var starts = 0;
        var peerStarts = 0;
        Exception? conflict = null;
        LeaseListItem? renewed = null;

        // Act
        await worker.WithLeaseAsync(route, 4, async token =>
        {
            starts++;
            // Probe beyond the original grant's expiry, when a callback running on its remainder
            // could overlap work in another session.
            var remaining = original.ExpiresIn - observed.Elapsed;

            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, token);

            renewed = (await peer.Lease.ListAsync(route, ct: token)).Items.Single();
            conflict = await Record.ExceptionAsync(() => competitor.WithLeaseAsync(route, 4, _ =>
            {
                peerStarts++;
                return ValueTask.CompletedTask;
            }, ct: token));
        }, new LeaseExecutionOptions { WaitForAvailability = true, Wait = TimeSpan.FromSeconds(10) }, ct);

        // Assert
        Assert.Contains("402", Assert.IsType<RequestTimeoutException>(failure).Message, StringComparison.Ordinal);
        Assert.True(dropped > 0);
        Assert.Equal(1, starts);
        Assert.NotEqual(original.OwnerId, renewed!.OwnerId);
        Assert.Equal(FitzErrorCodes.LeaseHeld, Assert.IsType<LeaseException>(conflict).DomainCode);
        Assert.Equal(0, peerStarts);
    }

    /// <summary>Reconnecting a client inside its lease term requires fresh granted authority before callbacks resume.</summary>
    [Fact]
    public async Task ShouldRequireFreshGrantsGivenCoordinationTransportReconnectsWithinLeaseTerm()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        await using var probe = await _broker.CreateClientAsync();
        var originalTransport = new TaskCompletionSource<ITransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new FitzClient(probe.Config with
        {
            Reconnect = new ReconnectOptions(Backoff: TimeSpan.FromMilliseconds(10)),
            TransportFactory = config =>
            {
                var transport = TransportResolver.Resolve(config with { TransportFactory = null });
                _ = originalTransport.TrySetResult(transport);
                return transport;
            }
        });
        await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(5)), ct);
        var realm = "reconnect-" + Uuid.CreateVersion4();
        var worker = "stable-worker";
        var shard = $"lease://{realm}/shards/0";
        var membership = $"lease://{realm}/members/{worker}";
        var runner = new FleetPartitionRunner(new FitzPartitionLeaseCompetitor(client.Lease),
            new FitzFleetMembership(client.Lease));
        var options = new FleetRunOptions
        {
            MembershipSelector = $"lease://{realm}/members/*",
            WorkerId = worker,
            LeaseTtl = TimeSpan.FromSeconds(10),
            ReconciliationInterval = TimeSpan.FromMilliseconds(100)
        };
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var run = runner.RunAsync([shard], async (route, token) =>
        {
            var attempt = Interlocked.Increment(ref starts);
            _ = (attempt == 1 ? first : second).TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                if (attempt == 1)
                    _ = cancelled.TrySetResult();
            }
        }, options, ct);
        await first.Task.WaitAsync(ct);
        var before = (await probe.Lease.ListAsync(shard, ct: ct)).Items.Single();
        var memberBefore = (await probe.Lease.ListAsync(membership, ct: ct)).Items.Single();
        var socket = await originalTransport.Task.WaitAsync(ct);

        // Act
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        Exception? interruption;
        LeaseListItem after;
        LeaseListItem memberAfter;
        TimeSpan reconnected;

        try
        {
            interruption = await Record.ExceptionAsync(() => socket.DisposeAsync().AsTask());
            await cancelled.Task.WaitAsync(ct);
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(5)), ct);
            reconnected = elapsed.Elapsed;
            await second.Task.WaitAsync(ct);
            after = (await probe.Lease.ListAsync(shard, ct: ct)).Items.Single();
            memberAfter = (await probe.Lease.ListAsync(membership, ct: ct)).Items.Single();
        }
        finally
        {
            await deadline.CancelAsync();
            await run;
        }

        // Assert
        Assert.True(interruption is null or System.Net.WebSockets.WebSocketException or
            OperationCanceledException { InnerException: System.Net.WebSockets.WebSocketException },
            interruption?.ToString());
        Assert.True(reconnected < before.ExpiresIn, $"Reconnected after {reconnected} with {before.ExpiresIn} remaining.");
        Assert.Equal(2, starts);
        Assert.NotEqual(before.HolderIncarnation, after.HolderIncarnation);
        Assert.NotEqual(memberBefore.HolderIncarnation, memberAfter.HolderIncarnation);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"Reconnect took {reconnected}, with {before.ExpiresIn} remaining at interruption. " +
            $"The old callback was cancelled and the worker resumed with fresh grants after {elapsed.Elapsed}.");
    }

    /// <summary>
    ///     Verifies that a lease held by <see cref="FleetPartitionRunner" /> survives well past its
    ///     own TTL, as long as the callback holding it keeps running — proving Fitz really does
    ///     renew it automatically, not just that the API shape suggests it should.
    /// </summary>
    [Fact]
    public async Task ShouldRenewLeaseAutomaticallyGivenCallbackOutlivingTtl()
    {
        // Arrange
        await using var client = await _broker.CreateClientAsync();
        var runner =
            new FleetPartitionRunner(new FitzPartitionLeaseCompetitor(client.Lease), new SingleWorkerMembership());
        var partition = $"lease://portia-integration/fleet/renewal-{Uuid.CreateVersion4()}";
        using var cts = new CancellationTokenSource();
        var iterationsCompleted = 0;
        var everCancelledBeforeWeAskedIt = false;

        var run = runner.RunAsync(
            [partition],
            async (_, ct) =>
            {
                // TTL is 2s; this callback runs for 6s — more than 2 renewal cycles. If Fitz
                // were not actually renewing the lease behind the scenes, WithLeaseAsync would
                // have long since torn this callback's token down well before this completes.
                for (var i = 0; i < 6 && !ct.IsCancellationRequested; i++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    iterationsCompleted++;
                }

                everCancelledBeforeWeAskedIt = ct.IsCancellationRequested;
            },
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(2)),
            cts.Token);

        await Task.Delay(TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken);
        cts.Cancel();

        // Act
        try
        {
            await run;
        }
        catch (OperationCanceledException)
        {
            // Expected — this test's own cancellation, not the lease being lost.
        }

        // Confirms the callback actually ran the whole way through — not just that the "was it
        // cancelled early" flag stayed at its unset default because the callback never ran at
        // all (e.g. the lease was never acquired in the first place, a real false-positive this
        // test hit once already with a malformed route).
        // Assert
        Assert.Equal(6, iterationsCompleted);
        Assert.False(everCancelledBeforeWeAskedIt);
    }

    /// <summary>
    ///     Verifies lease handoff: a worker holding a partition's lease that
    ///     disappears without releasing it gracefully (its connection is torn down, not a clean
    ///     shutdown) still frees that partition for another, already-waiting worker once the lease's
    ///     TTL lapses — real crash recovery, not just a cooperative handoff.
    /// </summary>
    [Fact]
    public async Task ShouldGrantPartitionToWaitingWorkerGivenHolderDisconnectsWithoutReleasing()
    {
        // Arrange
        var holderClient = await _broker.CreateClientAsync();
        await using var waiterClient = await _broker.CreateClientAsync();
        var partition = $"lease://portia-integration/fleet/crash-recovery-{Uuid.CreateVersion4()}";
        var holderAcquired = new TaskCompletionSource();
        var waiterAcquired = new TaskCompletionSource();

        var holderRunner = new FleetPartitionRunner(new FitzPartitionLeaseCompetitor(holderClient.Lease),
            new SingleWorkerMembership());
        using var holderCts = new CancellationTokenSource();
        var holderRun = holderRunner.RunAsync(
            [partition],
            (route, ct) =>
            {
                _ = route;
                _ = holderAcquired.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(2)),
            holderCts.Token);

        await holderAcquired.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var waiterRunner = new FleetPartitionRunner(new FitzPartitionLeaseCompetitor(waiterClient.Lease),
            new SingleWorkerMembership());
        using var waiterCts = new CancellationTokenSource();
        var waiterRun = waiterRunner.RunAsync(
            [partition],
            (route, ct) =>
            {
                _ = route;
                _ = waiterAcquired.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            SingleWorkerMembership.Options(TimeSpan.FromSeconds(2)),
            waiterCts.Token);

        // Simulate a crash: tear down the holder's connection without ever cancelling its own
        // token or letting FleetPartitionRunner release the lease cooperatively.
        await holderClient.DisposeAsync();

        // TTL is 2s; give it real margin past that for the broker to expire the lease and for
        // the waiter's blocked WithLeaseAsync call to actually win it.
        await waiterAcquired.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        waiterCts.Cancel();

        try
        {
            await waiterRun;
        }
        catch (OperationCanceledException)
        {
            // Expected.
        }


        holderCts.Cancel();

        // Act
        try
        {
            await holderRun;
        }
        catch (Exception)
        {
            // The holder's own connection is already gone; whatever this faults with isn't the
            // point of this test — only that the waiter really did take over is.
        }

        // Assert
        Assert.True(waiterAcquired.Task.IsCompletedSuccessfully);
    }
}
