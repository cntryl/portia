using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Cntryl.Portia;

/// <summary>
///     Verifies the durable reactor checkpoint store backed by Fitz KV: what it writes, what it reads
///     back, and how a failed write preserves the checkpoint from which a reactor replays.
/// </summary>
public sealed class FitzKvCheckpointStoreTests
{
    static readonly CheckpointIdentity Identity = new("reactor", EventStreamPattern.ForPattern("tenant", "orders"));

    /// <summary>A cursor alone cannot prove which source event was processed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectResumeGivenMissingOrStaleSourceEvidence(bool stale)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var checkpoints = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("tenant", "orders", id.ToString()), 0, [
            DomainEventSeed.Attach(new ValueChanged(1), id, 1),
            DomainEventSeed.Attach(new ValueChanged(2), id, 2),
            DomainEventSeed.Attach(new ValueChanged(3), id, 3)
        ], ct);
        var handler = new CheckpointBatchReactor();
        var reactor = TestProcessors.Reactor(handler, checkpoints, Identity.Pattern, Identity.ComponentName);
        var runner = new ReactorRunner(events);
        var saved = new ProjectionCheckpoint(await events.CursorAfterAsync(Identity.Pattern, 2));

        if (stale)
            _ = await runner.RunPassAsync(reactor, ProjectionCheckpoint.Start, new ProjectionRunOptions { MaxEventsPerPass = 1 }, ct);

        await checkpoints.SaveAsync(Identity, saved, ct);
        handler.Values.Clear();

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(reactor, saved, ct: ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Equal(saved, failure.Checkpoint);
        Assert.Contains("source record", Assert.IsType<InvalidOperationException>(failure.InnerException).Message,
            StringComparison.Ordinal);
        Assert.Empty(handler.Values);
        Assert.Equal(saved, await checkpoints.LoadAsync(Identity, ct));
    }

    /// <summary>
    ///     Another worker can advance the checkpoint while a pass resumes. That is a conflict to reload from,
    ///     not lost history to rebuild from.
    /// </summary>
    [Fact]
    public async Task ShouldReportAConflictGivenProgressAdvancedDuringResume()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        await using var services = await ServicesAsync(client, ct);
        client.AfterBatch = async () => _ = await PassAsync(services, ct);

        // Act
        var error = await Record.ExceptionAsync(() => PassAsync(services, ct));

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        _ = Assert.IsType<ProjectionConcurrencyException>(failure.InnerException);
        Assert.Equal([1, 2], services.GetRequiredService<CheckpointBatchReactor>().Values);
    }

    /// <summary>Evidence is only valid for the checkpoint it was saved with.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportAConflictGivenEvidenceForAnotherCheckpoint(bool reset)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new FitzKvCheckpointStore(new FakeKvClient(), "kv://portia/state/checkpoints");
        var sourceStore = (IReactionCheckpointSourceStore)store;
        var stream = new EventStreamAddress("tenant", "orders", "one");
        var loaded = new ProjectionCheckpoint(new EventCursor("one"));
        await sourceStore.SaveAsync(Identity, ProjectionCheckpoint.Start, loaded,
            new DomainEventPosition(stream, 0, Uuid.CreateVersion4()), ct);

        if (reset)
        {
            await store.SaveAsync(Identity, ProjectionCheckpoint.Start, ct);
        }
        else
        {
            await sourceStore.SaveAsync(Identity, loaded, new ProjectionCheckpoint(new EventCursor("two")),
                new DomainEventPosition(stream, 1, Uuid.CreateVersion4()), ct);
        }

        // Act
        var error = await Record.ExceptionAsync(() => sourceStore.ReadCheckpointSourceAsync(Identity, loaded, ct).AsTask());

        // Assert
        _ = Assert.IsType<ProjectionConcurrencyException>(error);
    }

    /// <summary>The checkpoint and its evidence need one read. Progress saved between two reads would split the pair.</summary>
    [Fact]
    public async Task ShouldReadEvidenceWithItsCheckpointGivenProgressSavedRightAfter()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = (IReactionCheckpointSourceStore)new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");
        var stream = new EventStreamAddress("tenant", "orders", "one");
        var loaded = new ProjectionCheckpoint(new EventCursor("one"));
        var source = new DomainEventPosition(stream, 0, Uuid.CreateVersion4());
        await store.SaveAsync(Identity, ProjectionCheckpoint.Start, loaded, source, ct);
        client.AfterBatch = () => store.SaveAsync(Identity, loaded, new ProjectionCheckpoint(new EventCursor("two")),
            new DomainEventPosition(stream, 1, Uuid.CreateVersion4()), ct).AsTask();

        // Act
        var evidence = await store.ReadCheckpointSourceAsync(Identity, loaded, ct);

        // Assert
        Assert.Equal(source, evidence);
        Assert.Equal([2], client.BatchRequestCounts);
    }

    static async Task<ServiceProvider> ServicesAsync(FakeKvClient client, CancellationToken ct)
    {
        var events = new InMemoryEventStore();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddSingleton<IProjectionCheckpointStore>(new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints"));
        _ = services.AddSingleton<CheckpointBatchReactor>();
        _ = services.AddPortia().AddReactor<CheckpointBatchReactor>(Identity.ComponentName, Identity.Pattern);
        var provider = services.BuildServiceProvider();
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("tenant", "orders", id.ToString());
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(1), id, 1)], ct);
        _ = await PassAsync(provider, ct);
        await events.AppendAsync(stream, 1, [DomainEventSeed.Attach(new ValueChanged(2), id, 2)], ct);
        return provider;
    }

    // One hosted pass: a fresh scope, the checkpoint hosting loads, and then the registered reactor's pass.
    static async Task<ProjectionPassResult> PassAsync(ServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkloadContext>()
            .Initialize(new WorkloadIdentity(Identity.ComponentName), Identity.ComponentName);
        var descriptor = (IWorkloadDescriptor)services.GetRequiredService<ReactorRegistration>();
        var checkpoint = await descriptor.LoadCheckpoint(scope.ServiceProvider, ProjectionRunOptions.Default, ct);
        return await descriptor.RunPass(scope.ServiceProvider, ProjectionRunOptions.Default, checkpoint, ct);
    }

    /// <summary>Resetting a cursor cannot attach an earlier receipt to a new cursor-only write.</summary>
    [Fact]
    public async Task ShouldDiscardSourceEvidenceGivenResetAndReusedReactorCursor()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new FitzKvCheckpointStore(new FakeKvClient(), "kv://portia/state/checkpoints");
        var sourceStore = (IReactionCheckpointSourceStore)store;
        var position = new DomainEventPosition(new EventStreamAddress("tenant", "orders", "one"), 0, Uuid.CreateVersion4());
        var saved = new ProjectionCheckpoint(new EventCursor("one"));
        await sourceStore.SaveAsync(Identity, ProjectionCheckpoint.Start, saved, position, ct);

        // Act
        await store.SaveAsync(Identity, ProjectionCheckpoint.Start, ct);
        await store.SaveAsync(Identity, saved, ct);
        var evidence = await sourceStore.ReadCheckpointSourceAsync(Identity, saved, ct);

        // Assert
        Assert.Equal(saved, await store.LoadAsync(Identity, ct));
        Assert.Null(evidence);
    }

    /// <summary>Ten ordered reactions share one buffered Fitz checkpoint commit.</summary>
    [Fact]
    public async Task ShouldCommitOneBufferedCheckpointGivenTenReadyReactions()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var checkpoints = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");
        var events = new InMemoryEventStore();
        var aggregate = Uuid.CreateVersion4();
        var values = Enumerable.Range(1, 10).ToArray();
        await events.AppendAsync(new EventStreamAddress("tenant", "orders", aggregate.ToString()), 0,
            values.Select(value => DomainEventSeed.Attach(new ValueChanged(value), aggregate, (ulong)value)).ToArray(), ct);
        var tail = await events.GetTailCursorAsync(Identity.Pattern, ct);
        var handler = new CheckpointBatchReactor();
        var reactor = TestProcessors.Reactor(handler, checkpoints, Identity.Pattern, Identity.ComponentName);

        // Act
        var checkpoint = await new ReactorRunner(events).RunAsync(reactor, ProjectionCheckpoint.Start, ct: ct);

        // Assert
        Assert.Equal(values, handler.Values);
        Assert.Equal(tail, checkpoint.Cursor);
        var transaction = Assert.Single(client.Transactions);
        Assert.Equal(KvMode.ReadWrite, transaction.Mode);
        Assert.Equal(KvDurability.Buffered, transaction.Durability);
        Assert.Equal(1, transaction.Commits);
        Assert.Equal(checkpoint, await checkpoints.LoadAsync(Identity, ct));
    }

    internal sealed class CheckpointBatchReactor : IReactorHandler<ValueChanged>
    {
        internal List<int> Values { get; } = [];

        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            Values.Add(context.Trigger.Value);
            return ValueTask.FromResult(Result.Success);
        }
    }

    /// <summary>A failure while saving source evidence rolls back the checkpoint in the same transaction.</summary>
    [Fact]
    public async Task ShouldPreserveCheckpointGivenSourceEvidenceWriteFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var checkpoints = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");
        var previous = new ProjectionCheckpoint(new EventCursor("before"));
        var next = new ProjectionCheckpoint(new EventCursor("after"));
        var stream = new EventStreamAddress("tenant", "orders", "original");
        var position = new DomainEventPosition(stream, 17, Uuid.CreateVersion4());
        await checkpoints.SaveAsync(Identity, previous, ct);
        var refused = new IOException("source evidence write failed");
        var checkpointKey = FitzKvCheckpoints.Key(Identity);
        client.RefuseWrite = (_, key, _) => key.Span.SequenceEqual(checkpointKey.Span) ? null : refused;

        // Act
        var error = await Record.ExceptionAsync(() => ((IReactionCheckpointSourceStore)checkpoints)
            .SaveAsync(Identity, previous, next, position, ct).AsTask());

        // Assert
        Assert.Same(refused, error);
        Assert.Equal(previous, await checkpoints.LoadAsync(Identity, ct));
        Assert.Single(client.Committed);
    }

    /// <summary>A persisted reset survives a new reactor store instance.</summary>
    [Fact]
    public async Task ShouldReloadStartGivenReset()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");
        await store.SaveAsync(Identity, new ProjectionCheckpoint(new EventCursor("progress")), TestContext.Current.CancellationToken);

        // Act
        await store.SaveAsync(Identity, ProjectionCheckpoint.Start, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start,
            await new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints").LoadAsync(Identity, TestContext.Current.CancellationToken));
        Assert.Equal("portia-checkpoint-v1\0"u8.ToArray(), Assert.Single(client.Committed).Value);
    }

    /// <summary>
    ///     Verifies that a component which has never checkpointed resumes from the start of its pattern
    ///     rather than reporting whatever a missing key decodes to.
    /// </summary>
    [Fact]
    public async Task ShouldLoadStartGivenNothingHasBeenSaved()
    {
        // Arrange
        var client = new FakeKvClient();

        // Act
        var checkpoint = await new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints").LoadAsync(Identity, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start, checkpoint);
        Assert.Equal(KvMode.ReadOnly, client.LastTransaction.Mode);
        Assert.Equal(1, client.LastTransaction.Disposals);
    }

    /// <summary>
    ///     Verifies that a saved cursor reads back unchanged, stored with the versioned prefix
    ///     that distinguishes opaque cursors from legacy big-endian offsets.
    /// </summary>
    [Fact]
    public async Task ShouldRoundTripCheckpointGivenVersionedFormat()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");

        // Act
        await store.SaveAsync(Identity, new ProjectionCheckpoint(new EventCursor("4096")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(new ProjectionCheckpoint(new EventCursor("4096")), await store.LoadAsync(Identity, TestContext.Current.CancellationToken));
        var stored = Assert.Single(client.Committed).Value;
        Assert.Equal("portia-checkpoint-v1\0"u8.ToArray().Concat("4096"u8.ToArray()), stored);
        Assert.Equal(KvDurability.Buffered, client.Transactions[0].Durability);
        Assert.Equal(KvMode.ReadWrite, client.Transactions[0].Mode);
    }

    /// <summary>Rejects historical unversioned checkpoint bytes without changing stored progress.</summary>
    [Fact]
    public async Task ShouldRejectCheckpointGivenLegacyBigEndianEncoding()
    {
        // Arrange
        var client = new FakeKvClient();
        var legacy = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(legacy, 4096);
        client.Committed[Encoding.UTF8.GetString(FitzKvCheckpoints.Key(Identity).Span)] = legacy;

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints").LoadAsync(Identity, TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidDataException>(exception);
        Assert.Equal(legacy, Assert.Single(client.Committed).Value);
    }

    /// <summary>Proves a current eight-byte cursor remains opaque because the current format is prefixed.</summary>
    [Fact]
    public async Task ShouldRoundTripCursorGivenEightByteOpaqueCursorLookingLikeLegacy()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");

        // Act
        await store.SaveAsync(Identity, new ProjectionCheckpoint(new EventCursor("cursor-8")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(new ProjectionCheckpoint(new EventCursor("cursor-8")), await store.LoadAsync(Identity, TestContext.Current.CancellationToken));
    }

    /// <summary>Rejects bytes which are neither a current prefixed cursor nor a legacy fixed-width offset.</summary>
    [Fact]
    public async Task ShouldRejectCheckpointGivenUnknownUnversionedEncoding()
    {
        // Arrange
        var client = new FakeKvClient();

        // Act
        client.Committed[Encoding.UTF8.GetString(FitzKvCheckpoints.Key(Identity).Span)] = "old"u8.ToArray();

        // Assert
        _ = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints").LoadAsync(Identity, TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Verifies that component name, pattern, and rebuild generation each key their own checkpoint —
    ///     two reactors sharing a route must never resume from each other's progress, and a rebuild
    ///     generation must never overwrite the live one.
    /// </summary>
    [Fact]
    public async Task ShouldKeepCheckpointsSeparateGivenDifferentComponentPatternAndRebuildGeneration()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");
        var identities = new[]
        {
            new CheckpointIdentity("reactor", pattern),
            new CheckpointIdentity("other", pattern),
            new CheckpointIdentity("reactor", EventStreamPattern.ForPattern("tenant", "returns")),
            new CheckpointIdentity("reactor", pattern, "rebuild-1")
        };

        // Act
        for (var index = 0; index < identities.Length; index++)
        {
            await store.SaveAsync(identities[index], new ProjectionCheckpoint(
                new EventCursor(((ulong)index + 1).ToString(CultureInfo.InvariantCulture))), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(identities.Length, client.Committed.Count);

        for (var index = 0; index < identities.Length; index++)
        {
            Assert.Equal(((ulong)index + 1).ToString(CultureInfo.InvariantCulture),
                (await store.LoadAsync(identities[index], TestContext.Current.CancellationToken)).Cursor.ToString());
        }
    }

    /// <summary>
    ///     Verifies that two components never contend for the same Fitz KV resource lock even though
    ///     the app configured one shared base route: each component's checkpoint transactions resolve
    ///     to a distinct derived route, so a broker that locks a resource per BEGIN never sees one
    ///     reactor's save block or conflict with another reactor's or projector's.
    /// </summary>
    [Fact]
    public async Task ShouldRouteToDifferentResourcesGivenDifferentComponents()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");
        var pattern = EventStreamPattern.ForPattern("tenant", "orders");

        await store.SaveAsync(new CheckpointIdentity("reactor-a", pattern),
            new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);
        await store.SaveAsync(new CheckpointIdentity("reactor-b", pattern),
            new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);

        // Act
        var routes = client.Transactions.Select(tx => tx.Route).Distinct().ToArray();

        // Assert
        Assert.Equal(2, routes.Length);
        Assert.All(routes,
            route => Assert.StartsWith("kv://portia/state/checkpoints-", route, StringComparison.Ordinal));
    }

    /// <summary>Verifies that the same component always resolves back to the same derived route.</summary>
    [Fact]
    public async Task ShouldRouteToSameResourceGivenSameComponentAcrossCalls()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");

        await store.SaveAsync(Identity, new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);

        // Act
        _ = await store.LoadAsync(Identity, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, client.Transactions.Count);
        Assert.Equal(client.Transactions[0].Route, client.Transactions[1].Route);
    }

    /// <summary>
    ///     Verifies that every tenant of one per-tenant reactor gets its own Fitz KV resource. Tenant
    ///     instances share a component name and run concurrently, so a route derived from the name
    ///     alone would make every tenant contend for one lock — contention that grows with tenant count.
    /// </summary>
    [Fact]
    public async Task ShouldRouteToDifferentResourcesGivenTenantsOfOneComponent()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");

        await store.SaveAsync(new CheckpointIdentity("reactor", EventStreamPattern.ForPattern("tenant-a", "orders")),
            new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);

        // Act
        await store.SaveAsync(new CheckpointIdentity("reactor", EventStreamPattern.ForPattern("tenant-b", "orders")),
            new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, client.Transactions.Select(tx => tx.Route).Distinct().Count());
    }

    /// <summary>
    ///     Verifies that one tenant's in-flight checkpoint write never blocks another tenant's save of
    ///     the same reactor against a broker that locks a whole resource per read-write transaction.
    /// </summary>
    [Fact]
    public async Task ShouldSaveCheckpointGivenAnotherTenantHoldingItsResource()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");
        var tenantA = new CheckpointIdentity("reactor", EventStreamPattern.ForPattern("tenant-a", "orders"));
        var tenantB = new CheckpointIdentity("reactor", EventStreamPattern.ForPattern("tenant-b", "orders"));
        await store.SaveAsync(tenantA, new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);
        await using var held = await client.BeginAsync(client.LastTransaction.Route, ct: TestContext.Current.CancellationToken);

        // Act
        await store.SaveAsync(tenantB, new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("1", (await store.LoadAsync(tenantB, TestContext.Current.CancellationToken)).Cursor.ToString());
    }

    /// <summary>
    ///     Verifies that a Fitz KV isolation conflict becomes <see cref="ProjectionConcurrencyException" />
    ///     so one catch covers every checkpoint store, with the broker's own exception kept as the inner
    ///     cause and the losing write rolled back rather than left staged.
    /// </summary>
    [Fact]
    public async Task ShouldThrowProjectionConcurrencyExceptionGivenIsolationConflict()
    {
        // Arrange
        var conflict = new KvException("conflict", "TX_CONFLICT", domainCode: FitzErrorCodes.KvIsolationConflict);
        var client = new FakeKvClient { CommitFailure = conflict };

        // Act
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");

        // Assert
        var error = await Assert.ThrowsAsync<ProjectionConcurrencyException>(async () =>
            await store.SaveAsync(Identity, new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken));

        Assert.Same(conflict, error.InnerException);
        Assert.Contains("reactor", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, client.LastTransaction.Rollbacks);
        Assert.Equal(1, client.LastTransaction.Disposals);
        Assert.Empty(client.Committed);
    }

    /// <summary>
    ///     Verifies a conflict names the component and stream area but not the bound pattern, whose
    ///     realm is a tenant for a per-tenant workload and whose resource can be an aggregate. The
    ///     message reaches error logs and trace exception events, which must not carry tenant data.
    /// </summary>
    [Fact]
    public async Task ShouldOmitIdentifiersFromMessageGivenConflict()
    {
        // Arrange
        var conflict = new KvException("conflict", "TX_CONFLICT", domainCode: FitzErrorCodes.KvIsolationConflict);
        var client = new FakeKvClient { CommitFailure = conflict };
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");

        // Act
        var identity = new CheckpointIdentity("reactor",
            EventStreamPattern.ForPattern("tenant-7f3a", "orders", "order-5c21"));

        // Assert
        var error = await Assert.ThrowsAsync<ProjectionConcurrencyException>(async () =>
            await store.SaveAsync(identity, new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken));

        Assert.Contains("reactor", error.Message, StringComparison.Ordinal);
        Assert.Contains("orders", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-7f3a", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("order-5c21", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that every other failure reaches the caller unchanged — only a structured isolation
    ///     conflict is retryable, so a transport or backend fault must not be disguised as one.
    /// </summary>
    /// <param name="atCommit"><see langword="true" /> to fail the commit; otherwise the staged put.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRethrowFailureUnchangedGivenNonConflictFailure(bool atCommit)
    {
        // Arrange
        var failure = new KvException("backend down", "KV_BACKEND", domainCode: FitzErrorCodes.KvBackendError);
        var client = new FakeKvClient();

        if (atCommit)
        {
            client.CommitFailure = failure;
        }
        else
        {
            client.PutFailure = failure;
        }

        // Act

        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");

        // Assert
        var error = await Assert.ThrowsAsync<KvException>(async () =>
            await store.SaveAsync(Identity, new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken));

        Assert.Same(failure, error);
        Assert.Equal(1, client.LastTransaction.Rollbacks);
        Assert.Equal(1, client.LastTransaction.Disposals);
        Assert.Empty(client.Committed);
    }

    /// <summary>
    ///     Verifies that cleanup never replaces the failure the caller needs to see: a rollback and a
    ///     disposal that both fail after a failed commit are swallowed, leaving the original commit
    ///     failure — the one that says whether the checkpoint advanced — as the thrown exception.
    /// </summary>
    [Fact]
    public async Task ShouldPreserveCommitFailureGivenRollbackAndDisposalAlsoFail()
    {
        // Arrange
        var failure = new KvException("commit failed", "KV_BACKEND", domainCode: FitzErrorCodes.KvBackendError);

        // Act
        var client = new FakeKvClient
        {
            CommitFailure = failure,
            RollbackFailure = new IOException("rollback failed"),
            DisposeFailure = new IOException("dispose failed")
        };

        // Assert
        var error = await Assert.ThrowsAsync<KvException>(async () =>
            await new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints")
                .SaveAsync(Identity, new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken));

        Assert.Same(failure, error);
        Assert.Equal(1, client.LastTransaction.Rollbacks);
        Assert.Equal(1, client.LastTransaction.Disposals);
    }

    /// <summary>
    ///     Verifies the other half of that rule: when the save itself succeeded there is no failure to
    ///     preserve, so a disposal fault is surfaced rather than silently swallowed — a broker that
    ///     cannot close its own transaction is not something to hide from the caller.
    /// </summary>
    [Fact]
    public async Task ShouldSurfaceDisposalFailureGivenTheSaveSucceeded()
    {
        // Arrange
        var client = new FakeKvClient { DisposeFailure = new IOException("dispose failed") };

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints")
                .SaveAsync(Identity, new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<IOException>(exception);
        Assert.Equal(0, client.LastTransaction.Rollbacks);
        Assert.Single(client.Committed);
    }

    /// <summary>
    ///     Verifies that a missing client or a route that is not shaped
    ///     <c>kv://{realm}/{area}/{resource}</c> is rejected at construction, rather than accepted and
    ///     then rejected by the broker on every single read and write for the life of the process.
    /// </summary>
    /// <param name="route">The route to construct with, or <see langword="null" /> to omit the client instead.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("portia/state/checkpoints")]
    [InlineData("kv://portia/state")]
    [InlineData("kv://portia/state/checkpoints/extra")]
    [InlineData("kv://portia//checkpoints")]
    [InlineData("kv://portia/state/*")]
    [InlineData("kv://portia/state/check points")]
    public void ShouldRejectGivenMissingClientOrMalformedRoute(string? route)
    {
        // Arrange
        var expected = route is null ? typeof(ArgumentNullException) : typeof(ArgumentException);

        // Act
        var exception = Record.Exception(() => route is null
            ? new FitzKvCheckpointStore(null!, "kv://portia/state/x")
            : new FitzKvCheckpointStore(new FakeKvClient(), route));

        // Assert
        Assert.IsType(expected, exception);
    }

    /// <summary>
    ///     Verifies that a missing identity is rejected before a transaction is opened, so a caller's bug
    ///     never leaves an abandoned transaction against the broker.
    /// </summary>
    /// <param name="saving"><see langword="true" /> to check the save path; otherwise the load path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectGivenMissingIdentityBeforeOpeningTransaction(bool saving)
    {
        // Arrange
        var client = new FakeKvClient();

        // Act
        var store = new FitzKvCheckpointStore(client, "kv://portia/state/checkpoints");

        // Assert
        _ = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            if (saving)
            {
                await store.SaveAsync(null!, ProjectionCheckpoint.Start, TestContext.Current.CancellationToken);
            }
            else
            {
                _ = await store.LoadAsync(null!, TestContext.Current.CancellationToken);
            }
        });

        Assert.Empty(client.Transactions);
    }
}
