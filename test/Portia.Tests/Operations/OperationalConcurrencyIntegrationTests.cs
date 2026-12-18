namespace Cntryl.Portia;

/// <summary>Checks Fitz's actual resource locking, rather than assuming a KV isolation model.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class OperationalConcurrencyIntegrationTests(FitzBrokerFixture broker)
{
    /// <summary>Handoff recovers from an abandoned Fitz transaction even when its client stays connected.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldFencePriorWriterGivenOpenTransactionAtLeaseExpiry(bool disconnect)
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        await using var old = await broker.CreateClientAsync();
        await using var replacement = await broker.CreateClientAsync();
        var realm = "operations-expiry-" + Uuid.CreateVersion4();
        var route = $"kv://{realm}/portia/checkpoints";
        var shard = $"lease://{realm}/shards/0";
        var oldJournal = new FitzOperationalStore(old.Kv, route);
        var newJournal = new FitzOperationalStore(replacement.Kv, route);
        var target = new OperationalTarget("reactor", $"stream://{realm}/events/*", OperationalScope.Global);
        var prior = new OperationalProcessorState(target, ProcessorKinds.Reactor, Guid.NewGuid(), 1,
            null, new OperationalProcessingSettings(1, 1, 3, 1, 1), [], null, [], [], [], 0, DateTimeOffset.UtcNow);
        var successor = prior with { OwnerSession = Guid.NewGuid(), Revision = 2 };
        _ = await oldJournal.CompareExchangeAsync(prior, 0, Guid.Empty, ct);
        await using var oldLease = await old.Lease.AcquireAsync(shard, TimeSpan.FromSeconds(2), TimeSpan.Zero, ct);
        await using var stranded = await old.Kv.BeginAsync(FitzKvCheckpoints.WorkloadRoute(route, target.Identity), ct: ct);

        // Act
        await using var newLease = await replacement.Lease.AcquireAsync(shard, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(6), ct);
        var lockFailure = await Record.ExceptionAsync(() =>
            newJournal.CompareExchangeAsync(successor, prior.Revision, prior.OwnerSession, ct).AsTask());
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        if (disconnect)
            await old.CloseAsync(ct);

        using var handoff = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var options = new FleetRunOptions { MembershipSelector = $"lease://{realm}/members/*" };
        handoff.CancelAfter(options.PartitionStopTimeout);
        bool acquired;

        while (true)
        {
            try
            {
                acquired = await newJournal.CompareExchangeAsync(successor, prior.Revision, prior.OwnerSession, handoff.Token);
                break;
            }
            catch (OperationalJournalWorkloadLockException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), handoff.Token);
            }
        }

        var staleWriter = disconnect ? newJournal : oldJournal;
        var staleAccepted = await staleWriter.CompareExchangeAsync(prior with { Revision = 2 },
            prior.Revision, prior.OwnerSession, ct);
        var committed = await newJournal.ReadAsync(target, ct);

        // Assert
        Assert.IsType<OperationalJournalWorkloadLockException>(lockFailure);
        Assert.True(acquired);
        Assert.False(staleAccepted);
        Assert.Equal(successor.OwnerSession, committed?.OwnerSession);
        Assert.Equal(successor.Revision, committed?.Revision);
        TestContext.Current.TestOutputHelper!.WriteLine($"Journal acquisition completed after {elapsed.Elapsed}.");
    }

    /// <summary>A blocked shared index does not move workers and each registration appears once after release.</summary>
    [Fact]
    public async Task ShouldRecoverSharedIndexRegistrationGivenRealFitzContention()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var first = await broker.CreateClientAsync();
        await using var second = await broker.CreateClientAsync();
        var realm = "operations-concurrency-" + Uuid.CreateVersion4();
        var route = $"kv://{realm}/portia/checkpoints";
        var firstJournal = new FitzOperationalStore(first.Kv, route);
        var secondJournal = new FitzOperationalStore(second.Kv, route);
        var targets = new[]
        {
            new OperationalTarget("reactor-one", $"stream://{realm}/events/*", OperationalScope.Global),
            new OperationalTarget("reactor-two", $"stream://{realm}/events/*", OperationalScope.Global)
        };
        var settings = new OperationalProcessingSettings(1, 1, 3, 1, 1);
        OperationalProcessorState Initial(OperationalTarget target) => new(target, ProcessorKinds.Reactor,
            Guid.NewGuid(), 1, null, settings, [], null, [], [], [], 0, DateTimeOffset.UtcNow);
        var initial = targets.Select(Initial).ToArray();
        var indexRoute = FitzKvCheckpoints.WorkloadRoute(route, "portia-operations-index", "global");
        await using var heldIndex = await first.Kv.BeginAsync(indexRoute, ct: ct);

        // Act
        var conflict = await Record.ExceptionAsync(() => secondJournal.CompareExchangeAsync(initial[0], 0,
            Guid.Empty, ct).AsTask());
        await heldIndex.RollbackAsync(ct);
        var firstAdded = await firstJournal.CompareExchangeAsync(initial[0], 0, Guid.Empty, ct);
        var secondAdded = await secondJournal.CompareExchangeAsync(initial[1], 0, Guid.Empty, ct);
        var listed = await firstJournal.ListAsync(OperationalScope.Global, ct);

        // Assert
        Assert.IsType<OperationalJournalIndexConflictException>(conflict);
        Assert.True(firstAdded);
        Assert.True(secondAdded);
        Assert.Equal(targets.Length, listed.Count);
        Assert.Equal(targets.Length, listed.Select(state => state.Target).Distinct().Count());
    }

    /// <summary>A workload lock, an unrelated journal and a stale revision have separate outcomes.</summary>
    [Fact]
    public async Task ShouldFenceWorkloadWriterAndPreserveUnrelatedProgressGivenRealFitzLocks()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var first = await broker.CreateClientAsync();
        await using var second = await broker.CreateClientAsync();
        var realm = "operations-workload-lock-" + Uuid.CreateVersion4();
        var route = $"kv://{realm}/portia/checkpoints";
        var firstJournal = new FitzOperationalStore(first.Kv, route);
        var secondJournal = new FitzOperationalStore(second.Kv, route);
        var target = new OperationalTarget("reactor", $"stream://{realm}/events/*", OperationalScope.Global);
        var unrelatedTarget = target with { Processor = "unrelated-reactor" };
        var owner = Guid.NewGuid();
        var initial = new OperationalProcessorState(target, ProcessorKinds.Reactor, owner, 1, null,
            new OperationalProcessingSettings(1, 1, 3, 1, 1), [], null, [], [], [], 0, DateTimeOffset.UtcNow);
        var next = initial with { Revision = 2, ConsecutiveFailures = 1 };
        Assert.True(await firstJournal.CompareExchangeAsync(initial, 0, Guid.Empty, ct));
        await using var heldWorkload = await first.Kv.BeginAsync(
            FitzKvCheckpoints.WorkloadRoute(route, target.Identity), ct: ct);

        // Act
        var conflict = await Record.ExceptionAsync(() => secondJournal.CompareExchangeAsync(next, 1, owner, ct).AsTask());
        var unrelated = new OperationalProcessorState(unrelatedTarget, ProcessorKinds.Reactor, Guid.NewGuid(), 1,
            null, initial.Settings, [], null, [], [], [], 0, DateTimeOffset.UtcNow);
        var unrelatedCommitted = await secondJournal.CompareExchangeAsync(unrelated, 0, Guid.Empty, ct);
        await heldWorkload.RollbackAsync(ct);
        var winner = await firstJournal.CompareExchangeAsync(next, 1, owner, ct);
        var stale = await secondJournal.CompareExchangeAsync(next, 1, owner, ct);
        var latest = await secondJournal.ReadAsync(target, ct);

        // Assert
        Assert.IsType<OperationalJournalWorkloadLockException>(conflict);
        Assert.True(unrelatedCommitted);
        Assert.True(winner);
        Assert.False(stale);
        Assert.Equal(2, latest!.Revision);
        Assert.Equal(1, latest.ConsecutiveFailures);
    }
}
