using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Cntryl.Portia;

/// <summary>
///     Verifies the Fitz KV projection store: that a derived repository's own domain writes and the
///     checkpoint Portia advances land in one atomic Fitz KV transaction, and that a batch which does
///     not commit leaves neither behind.
/// </summary>
public sealed class FitzKvProjectionStoreTests
{
    static readonly CheckpointIdentity Identity = new("orders", EventStreamPattern.ForPattern("tenant", "orders"));

    /// <summary>Evidence must belong to the active projection and be staged before commit.</summary>
    [Fact]
    public async Task ShouldRejectSourceEvidenceGivenForeignStreamOrFinishedBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new TotalsRepository(new FakeKvClient(), "kv://portia/state/orders");
        var sourceStore = (IProjectionSourceStore)store;
        var source = new DomainEventPosition(new EventStreamAddress("tenant", "orders", "one"), 0, Uuid.CreateVersion4());
        var foreign = source with { Stream = new EventStreamAddress("other", "orders", "one") };
        var checkpoint = new ProjectionCheckpoint(new EventCursor("one"));
        await using var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);

        // Act
        var wrongStream = await Record.ExceptionAsync(() => sourceStore.StageCheckpointSourceAsync(foreign, ct).AsTask());
        await sourceStore.StageCheckpointSourceAsync(source, ct);
        await batch.CommitAsync(checkpoint, ct);
        var late = await Record.ExceptionAsync(() => sourceStore.StageCheckpointSourceAsync(source, ct).AsTask());

        // Assert
        Assert.Equal("source", Assert.IsType<ArgumentException>(wrongStream).ParamName);
        Assert.Contains("finished", Assert.IsType<InvalidOperationException>(late).Message, StringComparison.Ordinal);
        Assert.Equal(source, await sourceStore.ReadCheckpointSourceAsync(new ProjectionBatchContext(Identity, checkpoint), ct));
    }

    /// <summary>Resetting a projection removes evidence from its previous generation of writes.</summary>
    [Fact]
    public async Task ShouldDiscardSourceEvidenceGivenResetAndReusedProjectionCursor()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new TotalsRepository(new FakeKvClient(), "kv://portia/state/orders");
        var sourceStore = (IProjectionSourceStore)store;
        var position = new DomainEventPosition(new EventStreamAddress("tenant", "orders", "one"), 0, Uuid.CreateVersion4());
        var saved = new ProjectionCheckpoint(new EventCursor("one"));
        await using (var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct))
        {
            await sourceStore.StageCheckpointSourceAsync(position, ct);
            await batch.CommitAsync(saved, ct);
        }

        // Act
        await using (var reset = await store.BeginAsync(new ProjectionBatchContext(Identity, saved), ct))
            await reset.CommitAsync(ProjectionCheckpoint.Start, ct);

        await using (var next = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct))
            await next.CommitAsync(saved, ct);

        var evidence = await sourceStore.ReadCheckpointSourceAsync(new ProjectionBatchContext(Identity, saved), ct);

        // Assert
        Assert.Equal(saved, await store.LoadCheckpointAsync(Identity, ct));
        Assert.Null(evidence);
    }

    /// <summary>Full reads must save the source identity, even when the final event only advances progress.</summary>
    [Fact]
    public async Task ShouldRejectResumeGivenReplacedFullProjectionCheckpointEvent()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new TotalsRepository(new FakeKvClient(), "kv://portia/state/orders");
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("tenant", "orders", id.ToString());
        await events.AppendAsync(stream, 0, [
            DomainEventSeed.Attach(new ValueChanged(1), id, 1),
            DomainEventSeed.Attach(new ValueAudited("tail"), id, 2),
            DomainEventSeed.Attach(new ValueChanged(3), id, 3)
        ], ct);
        var handler = new RecordingProjection();
        var projector = TestProcessors.Projector(handler, store, Identity.Pattern, Identity.ComponentName);
        var replacement = new ReusedOffsetReader(events, DomainEventSeed.Attach(new ValueChanged(2), id, 2));

        // Act
        var checkpoint = await new ProjectorRunner(events).RunAsync(projector, ProjectionCheckpoint.Start,
            new ProjectionRunOptions { MaxEventsPerPass = 2 }, ct);
        var error = await Record.ExceptionAsync(() => new ProjectorRunner(replacement).RunAsync(projector, checkpoint, ct: ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Equal(checkpoint, failure.Checkpoint);
        Assert.Contains("source record", Assert.IsType<InvalidOperationException>(failure.InnerException).Message,
            StringComparison.Ordinal);
        Assert.Equal(await events.CursorAfterAsync(Identity.Pattern, 2), checkpoint.Cursor);
        Assert.Equal(checkpoint, await store.LoadCheckpointAsync(Identity, ct));
        Assert.Equal([1], handler.Values);
    }

    /// <summary>
    ///     Another worker can save progress after this one loads its checkpoint. That is a conflict to reload
    ///     from. Reporting lost history would advise a rebuild of a sound projection.
    /// </summary>
    [Fact]
    public async Task ShouldReportAConflictGivenProgressSavedDuringResume()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var store = new TotalsRepository(new FakeKvClient(), "kv://portia/state/orders");
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("tenant", "orders", id.ToString()), 0, [
            DomainEventSeed.Attach(new ValueChanged(1), id, 1),
            DomainEventSeed.Attach(new ValueChanged(2), id, 2),
            DomainEventSeed.Attach(new ValueChanged(3), id, 3)
        ], ct);
        var handler = new RecordingProjection();
        var projector = TestProcessors.Projector(handler, store, Identity.Pattern, Identity.ComponentName);
        var runner = new ProjectorRunner(events);
        var loaded = await runner.RunAsync(projector, ProjectionCheckpoint.Start,
            new ProjectionRunOptions { MaxEventsPerPass = 1 }, ct);
        var saved = await runner.RunAsync(projector, loaded, ct: ct);

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(projector, loaded, ct: ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        _ = Assert.IsType<ProjectionConcurrencyException>(failure.InnerException);
        Assert.Equal([1, 2, 3], handler.Values);
        Assert.Equal(saved, await store.LoadCheckpointAsync(Identity, ct));
    }

    internal sealed class RecordingProjection : IProjectorHandler<ValueChanged>
    {
        internal List<int> Values { get; } = [];

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            Values.Add(context.Trigger.Value);
            return ValueTask.FromResult(Result.Success);
        }
    }

    /// <summary>Failure stages crossed with healthy and failing cleanup paths.</summary>
    public static TheoryData<string, bool> BeginValidationFailures => new()
    {
        { "read", false },
        { "read", true },
        { "cancellation", false },
        { "cancellation", true },
        { "decode", false },
        { "decode", true },
        { "stale", false },
        { "stale", true }
    };

    /// <summary>
    ///     Every failure after BEGIN must relinquish the transaction, preserve the validation failure,
    ///     and leave the store reusable even when rollback and disposal themselves fail.
    /// </summary>
    [Theory]
    [MemberData(nameof(BeginValidationFailures))]
    public async Task ShouldCleanUpAndRemainReusableGivenBeginValidationFailure(
        string failureKind,
        bool cleanupFails
    )
    {
        // Arrange
        var original = new IOException("checkpoint read failed");
        using var cancellation = new CancellationTokenSource();
        var client = new FakeKvClient();
        var repository = new TotalsRepository(client, "kv://portia/state/orders");
        var supplied = ProjectionCheckpoint.Start;
        var key = FitzKvCheckpoints.Key(Identity);

        switch (failureKind)
        {
            case "read":
                client.GetFailure = original;
                break;
            case "cancellation":
                client.CancelDuringGet = cancellation;
                break;
            case "decode":
                client.Committed[Encoding.UTF8.GetString(key.Span)] = [1, 2, 3];
                break;
            case "stale":
                client.Committed[Encoding.UTF8.GetString(key.Span)] =
                    FitzKvCheckpoints.Encode(new EventCursor("authoritative")).ToArray();
                break;
            default:
                throw new InvalidOperationException($"Unknown failure kind '{failureKind}'.");
        }


        var checkpointBeforeFailure = client.Read(key)?.ToArray();

        if (cleanupFails)
        {
            client.RollbackFailure = new IOException("rollback failed");
            client.DisposeFailure = new IOException("dispose failed");
        }

        // Act
        Exception error;

        // Assert
        if (failureKind == "read")
        {
            error = await Assert.ThrowsAsync<IOException>(async () =>
                await repository.BeginAsync(new ProjectionBatchContext(Identity, supplied), TestContext.Current.CancellationToken));
            Assert.Same(original, error);
        }
        else if (failureKind == "cancellation")
        {
            error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await repository.BeginAsync(new ProjectionBatchContext(Identity, supplied), cancellation.Token));
            Assert.Equal(cancellation.Token, ((OperationCanceledException)error).CancellationToken);
        }
        else if (failureKind == "decode")
        {
            error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await repository.BeginAsync(new ProjectionBatchContext(Identity, supplied), TestContext.Current.CancellationToken));
        }
        else
        {
            error = await Assert.ThrowsAsync<ProjectionConcurrencyException>(async () =>
                await repository.BeginAsync(new ProjectionBatchContext(Identity, supplied), TestContext.Current.CancellationToken));
        }

        var failed = client.LastTransaction;
        Assert.Equal(1, failed.Rollbacks);
        Assert.Equal(1, failed.Disposals);
        Assert.Equal(0, failed.Commits);
        Assert.False(Assert.Single(client.RollbackTokens).CanBeCanceled);
        Assert.Equal(checkpointBeforeFailure, client.Read(key));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => repository.AddAsync("outside", 1));
        Assert.Null(client.Read(TotalsRepository.DataKey("outside")));

        client.GetFailure = null;
        client.CancelDuringGet = null;
        client.RollbackFailure = null;
        client.DisposeFailure = null;
        client.Committed.Remove(Encoding.UTF8.GetString(key.Span));
        await using (var batch = await repository.BeginAsync(
                         new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await repository.AddAsync("total", 12);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("reused")), TestContext.Current.CancellationToken);
        }

        Assert.Equal("12", Encoding.UTF8.GetString(client.Read(TotalsRepository.DataKey("total"))!));
        Assert.Equal(2, client.Transactions.Count);
    }

    /// <summary>A committed reset can be loaded and used to begin the next batch.</summary>
    [Fact]
    public async Task ShouldReloadStartGivenResetBatch()
    {
        // Arrange
        var client = new FakeKvClient();
        const string route = "kv://portia/state/orders";
        var store = new TotalsRepository(client, route);
        var progress = new ProjectionCheckpoint(new EventCursor("progress"));
        await using (var batch =
                     await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await batch.CommitAsync(progress, TestContext.Current.CancellationToken);
        }

        // Act
        await using (var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, progress), TestContext.Current.CancellationToken))
            await batch.CommitAsync(ProjectionCheckpoint.Start, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start, await new FitzKvCheckpointStore(client, route).LoadAsync(Identity, TestContext.Current.CancellationToken));
        var fresh = new TotalsRepository(client, route);
        Assert.Equal(ProjectionCheckpoint.Start, await fresh.LoadCheckpointAsync(Identity, TestContext.Current.CancellationToken));
        await using (var batch =
                     await fresh.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await batch.CommitAsync(progress, TestContext.Current.CancellationToken);
        }

        Assert.Equal(progress, await fresh.LoadCheckpointAsync(Identity, TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Verifies the whole point of sharing a transaction: the repository's domain write and the
    ///     checkpoint become visible together, in one commit, and never separately.
    /// </summary>
    [Fact]
    public async Task ShouldCommitWritesAndCheckpointInOneTransactionGivenRepositoryWrites()
    {
        // Arrange
        var client = new FakeKvClient();

        // Act
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Assert
        await using (var batch =
                     await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await store.AddAsync("total", 12);
            Assert.Empty(client.Committed);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("9")), TestContext.Current.CancellationToken);
        }

        Assert.Equal(1, client.LastTransaction.Commits);
        Assert.Equal(KvDurability.Buffered, client.LastTransaction.Durability);
        Assert.Equal("12", Encoding.UTF8.GetString(client.Read(TotalsRepository.DataKey("total"))!));
        Assert.Equal(new ProjectionCheckpoint(new EventCursor("9")), await store.LoadCheckpointAsync(Identity, TestContext.Current.CancellationToken));
    }

    /// <summary>Unversioned checkpoint bytes are rejected before a projection can stage writes.</summary>
    [Fact]
    public async Task ShouldRejectUnversionedCheckpointGivenProjectionBegin()
    {
        // Arrange
        var client = new FakeKvClient();
        var unversioned = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(unversioned, 8);
        var key = FitzKvCheckpoints.Key(Identity);
        client.Committed[Encoding.UTF8.GetString(key.Span)] = unversioned;
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await store.BeginAsync(new ProjectionBatchContext(Identity,
                new ProjectionCheckpoint(new EventCursor("8"))), TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidDataException>(exception);
        Assert.Equal(unversioned, client.Read(key));
        Assert.Equal(0, client.LastTransaction.Commits);
        Assert.Equal(1, client.LastTransaction.Disposals);
    }

    /// <summary>
    ///     Verifies that a batch disposed without committing rolls its transaction back, so a pass that
    ///     faults midway leaves neither half-applied projection data nor an advanced checkpoint.
    /// </summary>
    [Fact]
    public async Task ShouldRollBackGivenBatchDisposedWithoutCommitting()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Act
        await using (await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
            await store.AddAsync("total", 12);

        // Assert
        Assert.Equal(1, client.LastTransaction.Rollbacks);
        Assert.Equal(0, client.LastTransaction.Commits);
        Assert.Equal(1, client.LastTransaction.Disposals);
        Assert.Empty(client.Committed);
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadCheckpointAsync(Identity, TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Verifies that disposing a committed batch does not roll the transaction back a second time —
    ///     the committed work stays committed and the broker sees one terminal call, not two.
    /// </summary>
    [Fact]
    public async Task ShouldNotRollBackGivenCommittedBatchDisposed()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Act
        await using (var batch =
                     await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(0, client.LastTransaction.Rollbacks);
        Assert.Equal(1, client.LastTransaction.Commits);
        Assert.Equal(1, client.LastTransaction.Disposals);
    }

    /// <summary>
    ///     The batch reports what it knows about a commit: a failure before the commit request or an
    ///     isolation conflict did not commit, a failed commit request is unconfirmed, and an acknowledged
    ///     commit committed. The runner reconciles only the unconfirmed outcome.
    /// </summary>
    /// <param name="failure">Where the commit fails, or <c>none</c>.</param>
    /// <param name="expected">The evidence the batch must report.</param>
    [Theory]
    [InlineData("put", ProjectionCommitOutcome.NotCommitted)]
    [InlineData("conflict", ProjectionCommitOutcome.NotCommitted)]
    [InlineData("commit", ProjectionCommitOutcome.Unconfirmed)]
    [InlineData("none", ProjectionCommitOutcome.Committed)]
    public async Task ShouldReportCommitOutcomeGivenCommitStage(string failure, ProjectionCommitOutcome expected)
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");
        await using var batch =
            await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
        await store.AddAsync("total", 12);
        client.PutFailure = failure == "put" ? new IOException("put failed") : null;
        client.CommitFailure = failure switch
        {
            "conflict" => new KvException("conflict", "TX_CONFLICT", domainCode: FitzErrorCodes.KvIsolationConflict),
            "commit" => new IOException("connection lost during commit"),
            _ => null
        };

        // Act
        var error = await Record.ExceptionAsync(() =>
            batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Equal(failure == "none", error is null);
        Assert.Equal(expected, Assert.IsAssignableFrom<IProjectionCommitEvidence>(batch).CommitOutcome);
    }

    /// <summary>
    ///     Verifies that a Fitz KV isolation conflict becomes <see cref="ProjectionConcurrencyException" />
    ///     naming the projection, so the hosted service knows to reload the authoritative checkpoint
    ///     instead of replaying from its stale in-memory one.
    /// </summary>
    [Fact]
    public async Task ShouldThrowProjectionConcurrencyExceptionGivenIsolationConflict()
    {
        // Arrange
        var conflict = new KvException("conflict", "TX_CONFLICT", domainCode: FitzErrorCodes.KvIsolationConflict);
        var client = new FakeKvClient { CommitFailure = conflict };
        var store = new TotalsRepository(client, "kv://portia/state/orders");
        await using var batch =
            await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);

        // Act
        await store.AddAsync("total", 12);

        // Assert
        var error = await Assert.ThrowsAsync<ProjectionConcurrencyException>(async () =>
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken));

        Assert.Same(conflict, error.InnerException);
        Assert.Contains("orders", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, client.LastTransaction.Rollbacks);
        Assert.Empty(client.Committed);
    }

    /// <summary>
    ///     Verifies that any other commit failure reaches the caller unchanged, and that disposing the
    ///     failed batch afterwards does not roll back a second time.
    /// </summary>
    [Fact]
    public async Task ShouldRethrowAndRollBackOnceGivenNonConflictCommitFailure()
    {
        // Arrange
        var failure = new KvException("backend down", "KV_BACKEND", domainCode: FitzErrorCodes.KvBackendError);
        var client = new FakeKvClient { CommitFailure = failure };
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Act
        var batch = await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);

        // Assert
        var error = await Assert.ThrowsAsync<KvException>(async () =>
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken));
        await batch.DisposeAsync();

        Assert.Same(failure, error);
        Assert.Equal(1, client.LastTransaction.Rollbacks);
        Assert.Equal(1, client.LastTransaction.Disposals);
    }

    /// <summary>
    ///     Verifies that a rollback which itself fails after a failed commit is swallowed, leaving the
    ///     commit failure as the exception the caller sees.
    /// </summary>
    [Fact]
    public async Task ShouldPreserveCommitFailureGivenRollbackAlsoFails()
    {
        // Arrange
        var failure = new KvException("commit failed", "KV_BACKEND", domainCode: FitzErrorCodes.KvBackendError);
        var client = new FakeKvClient { CommitFailure = failure, RollbackFailure = new IOException("rollback failed") };
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Act
        await using var batch =
            await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);

        // Assert
        var error = await Assert.ThrowsAsync<KvException>(async () =>
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken));

        Assert.Same(failure, error);
    }

    /// <summary>
    ///     Verifies that a component which has never checkpointed resumes from the start of its pattern,
    ///     read through its own read-only transaction rather than the batch's.
    /// </summary>
    [Fact]
    public async Task ShouldLoadStartGivenNothingSaved()
    {
        // Arrange
        var client = new FakeKvClient();

        // Act
        var checkpoint = await new TotalsRepository(client, "kv://portia/state/orders").LoadCheckpointAsync(Identity, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start, checkpoint);
        Assert.Equal(KvMode.ReadOnly, client.LastTransaction.Mode);
    }

    /// <summary>
    ///     Verifies that a rebuild generation commits to its own keys, leaving the live generation's
    ///     checkpoint untouched so a rebuild never repoints the deployment that is still serving reads.
    /// </summary>
    [Fact]
    public async Task ShouldNotDisturbLiveCheckpointGivenCommittedRebuildGeneration()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");
        var rebuild = new CheckpointIdentity(
            Identity.ComponentName, EventStreamPattern.ForPattern("tenant", "orders"), "rebuild-1");
        await using (var live = await store.BeginAsync(new ProjectionBatchContext(Identity,
                         ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await live.CommitAsync(new ProjectionCheckpoint(new EventCursor("2")), TestContext.Current.CancellationToken);
        }

        // Act
        await using (var batch =
                     await store.BeginAsync(new ProjectionBatchContext(rebuild, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("7")), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(new ProjectionCheckpoint(new EventCursor("2")), await store.LoadCheckpointAsync(Identity, TestContext.Current.CancellationToken));
        Assert.Equal(new ProjectionCheckpoint(new EventCursor("7")), await store.LoadCheckpointAsync(rebuild, TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Verifies that beginning a second batch while one is still open fails fast. The store hands
    ///     derived repositories one shared transaction, so a second begin would silently retarget the
    ///     open batch's writes and commit — or roll back — the wrong transaction.
    /// </summary>
    [Fact]
    public async Task ShouldRejectSecondBatchGivenOneBatchOpen()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Act
        await using var batch =
            await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken));

        Assert.Contains("already open", error.Message, StringComparison.OrdinalIgnoreCase);
        _ = Assert.Single(client.Transactions);
    }

    /// <summary>
    ///     Verifies that the store is usable again once its batch is disposed — the single-batch rule
    ///     bounds concurrency, it does not permanently retire the store after one pass.
    /// </summary>
    [Fact]
    public async Task ShouldAcceptAnotherBatchGivenPreviousBatchDisposed()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");
        await using (var first =
                     await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await first.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);
        }

        // Act
        await using (var second =
                     await store.BeginAsync(new ProjectionBatchContext(Identity,
                         new ProjectionCheckpoint(new EventCursor("1"))), TestContext.Current.CancellationToken))
        {
            await second.CommitAsync(new ProjectionCheckpoint(new EventCursor("2")), TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(2, client.Transactions.Count);
        Assert.Equal(new ProjectionCheckpoint(new EventCursor("2")), await store.LoadCheckpointAsync(Identity, TestContext.Current.CancellationToken));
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
    public void ShouldRejectConstructionGivenMissingClientOrMalformedRoute(string? route)
    {
        // Arrange
        var expected = route is null ? typeof(ArgumentNullException) : typeof(ArgumentException);

        // Act
        var exception = Record.Exception(() => route is null
            ? new TotalsRepository(null!, "kv://portia/state/orders")
            : new TotalsRepository(new FakeKvClient(), route));

        // Assert
        Assert.IsType(expected, exception);
    }

    /// <summary>
    ///     Verifies that a missing identity or batch context is rejected before a transaction is opened.
    /// </summary>
    /// <param name="beginning"><see langword="true" /> to check the begin path; otherwise the load path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectBeforeOpeningTransactionGivenMissingArgument(bool beginning)
    {
        // Arrange
        var client = new FakeKvClient();

        // Act
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Assert
        _ = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            if (beginning)
            {
                _ = await store.BeginAsync(null!, TestContext.Current.CancellationToken);
            }
            else
            {
                _ = await store.LoadCheckpointAsync(null!, TestContext.Current.CancellationToken);
            }
        });

        Assert.Empty(client.Transactions);
    }

    /// <summary>
    ///     Verifies that the configured route is a base, not one shared resource: each tenant of a
    ///     per-tenant projector, and each projector sharing a base route, transacts against its own
    ///     derived Fitz KV resource, so none of them can contend for another's lock.
    /// </summary>
    [Fact]
    public async Task ShouldRouteToOwnResourceGivenEachWorkload()
    {
        // Arrange
        var client = new FakeKvClient();
        CheckpointIdentity[] workloads =
        [
            new("orders", EventStreamPattern.ForPattern("tenant-a", "orders")),
            new("orders", EventStreamPattern.ForPattern("tenant-b", "orders")),
            new("invoices", EventStreamPattern.ForPattern("tenant-a", "orders"))
        ];

        foreach (var workload in workloads)
        {
            await using var batch = await new TotalsRepository(client, "kv://portia/state/orders",
                    workload.ComponentName)
                .BeginAsync(new ProjectionBatchContext(workload, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);
        }

        // Act
        var routes = client.Transactions.Select(tx => tx.Route).Distinct().ToArray();

        // Assert
        Assert.Equal(workloads.Length, routes.Length);
        Assert.All(routes, route => Assert.StartsWith("kv://portia/state/orders-", route, StringComparison.Ordinal));
    }

    /// <summary>
    ///     Verifies that one tenant's open projection batch never blocks another tenant's batch for the
    ///     same projector against a broker that locks a whole resource per read-write transaction.
    /// </summary>
    [Fact]
    public async Task ShouldBeginBatchGivenAnotherTenantsBatchOpen()
    {
        // Arrange
        var client = new FakeKvClient();
        var tenantA = new CheckpointIdentity("orders", EventStreamPattern.ForPattern("tenant-a", "orders"));
        var tenantB = new CheckpointIdentity("orders", EventStreamPattern.ForPattern("tenant-b", "orders"));
        await using var open = await new TotalsRepository(client, "kv://portia/state/orders")
            .BeginAsync(new ProjectionBatchContext(tenantA, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            await using var other = await new TotalsRepository(client, "kv://portia/state/orders")
                .BeginAsync(new ProjectionBatchContext(tenantB, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
            await other.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);
        });

        // Assert
        Assert.Null(exception);
    }

    /// <summary>
    ///     Verifies that a query-side read opens a read-only transaction on exactly the resource the
    ///     projector's batch wrote for that realm, so it sees the committed data without ever taking the
    ///     write lock the projector needs.
    /// </summary>
    [Fact]
    public async Task ShouldReadWithoutWriteLockGivenProjectorWroteToSameResource()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");
        var identity = new CheckpointIdentity("orders", EventStreamPattern.ForPattern("tenant-a", "orders"));
        await using (var batch =
                     await store.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await store.AddAsync("widgets", 12);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);
        }

        // Act
        var total = await store.ReadTotalAsync("tenant-a", "widgets");

        // Assert
        Assert.Equal("12", total);
        Assert.Equal(client.Transactions[0].Route, client.LastTransaction.Route);
        Assert.Equal(KvMode.ReadOnly, client.LastTransaction.Mode);
    }

    /// <summary>
    ///     Verifies that each realm's read opens that realm's own resource — the one the projector's batch
    ///     for that realm writes — rather than another realm's.
    /// </summary>
    [Fact]
    public async Task ShouldReadFromOwnResourceGivenEachRealm()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");
        var tenantB = new CheckpointIdentity("orders", EventStreamPattern.ForPattern("tenant-b", "orders"));
        await using (var batch =
                     await store.BeginAsync(new ProjectionBatchContext(tenantB, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken))
        {
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), TestContext.Current.CancellationToken);
        }

        _ = await store.ReadTotalAsync("tenant-a", "widgets");
        var tenantARoute = client.LastTransaction.Route;

        // Act
        _ = await store.ReadTotalAsync("tenant-b", "widgets");

        // Assert
        Assert.NotEqual(client.Transactions[0].Route, tenantARoute);
        Assert.Equal(client.Transactions[0].Route, client.LastTransaction.Route);
    }

    /// <summary>
    ///     Verifies that a query-side read is refused while a batch is open on the same store. It would
    ///     see only committed data, never the batch's staged writes, so a repository computing a write
    ///     from it — a read-modify-write through the query path — would silently lose updates; reads
    ///     during a batch belong on the batch's own transaction.
    /// </summary>
    [Fact]
    public async Task ShouldRejectQueryReadGivenBatchOpen()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Act
        await using var batch =
            await store.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.ReadTotalAsync("tenant", "widgets"));

        Assert.Contains("Transaction", error.Message, StringComparison.Ordinal);
        _ = Assert.Single(client.Transactions);
    }

    /// <summary>
    ///     Verifies that a repository refuses to load or begin for any projector but the one it was
    ///     constructed for, before opening a transaction. Its reads derive their resource from that
    ///     name, so accepting another component's batches would put the data where no read looks.
    /// </summary>
    /// <param name="beginning"><see langword="true" /> to check the begin path; otherwise the load path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectWorkloadGivenWorkloadForAnotherProjector(bool beginning)
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new TotalsRepository(client, "kv://portia/state/orders");

        // Act
        var other = new CheckpointIdentity("Shop.OrdersProjector", EventStreamPattern.ForPattern("tenant", "orders"));

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (beginning)
            {
                _ = await store.BeginAsync(new ProjectionBatchContext(other, ProjectionCheckpoint.Start), TestContext.Current.CancellationToken);
            }
            else
            {
                _ = await store.LoadCheckpointAsync(other, TestContext.Current.CancellationToken);
            }
        });

        Assert.Contains("'orders'", error.Message, StringComparison.Ordinal);
        Assert.Contains("'Shop.OrdersProjector'", error.Message, StringComparison.Ordinal);
        Assert.Empty(client.Transactions);
    }

    /// <summary>Verifies that a blank projector name or read realm is rejected up front.</summary>
    [Fact]
    public async Task ShouldRejectConstructionGivenBlankComponentNameOrRealm()
    {
        // Arrange
        var client = new FakeKvClient();

        // Act
        var blank = Record.Exception(() =>
            new TotalsRepository(new FakeKvClient(), "kv://portia/state/orders", " "));
        var missing = Record.Exception(() =>
            new TotalsRepository(new FakeKvClient(), "kv://portia/state/orders", null!));
        var read = await Record.ExceptionAsync(async () =>
            await new TotalsRepository(client, "kv://portia/state/orders").ReadTotalAsync(" ", "widgets"));

        // Assert
        _ = Assert.IsType<ArgumentException>(blank);
        _ = Assert.IsType<ArgumentNullException>(missing);
        _ = Assert.IsType<ArgumentException>(read);
        Assert.Empty(client.Transactions);
    }

    // A minimal derived repository: it writes its own domain keys through the shared transaction,
    // exactly as a real projection repository is meant to.
    sealed class TotalsRepository(IKvClient client, string route, string componentName = "orders")
        : FitzKvProjectionStore(client, route, componentName)
    {
        public static ReadOnlyMemory<byte> DataKey(string name) => Encoding.UTF8.GetBytes("total\0" + name);

        public Task AddAsync(string name, int amount) =>
            Transaction.PutAsync(DataKey(name),
                Encoding.UTF8.GetBytes(amount.ToString(CultureInfo.InvariantCulture)));

        public async Task<string?> ReadTotalAsync(string realm, string name)
        {
            await using var tx = await BeginReadAsync(realm);
            var result = await tx.GetAsync(DataKey(name));
            return result is KvFound { Value: var resultBytes } ? Encoding.UTF8.GetString(resultBytes.Span) : null;
        }
    }
}
