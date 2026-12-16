// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112

namespace Cntryl.Portia;

/// <summary>Projection authority remains in the application repository during operational recovery.</summary>
public sealed partial class OperationalProjectionTests
{
    static readonly OperationalTarget Target = new("operational-projector", "stream://test/operational/*",
        OperationalScope.Global);

    static readonly OperationalProcessingSettings Settings = new(512, 4096, 1, TimeSpan.TicksPerMillisecond,
        TimeSpan.TicksPerSecond);

    /// <summary>A rejected journal confirmation still records the progress committed by the projector.</summary>
    [Fact]
    public async Task ShouldBlockAtNativeProgressGivenProjectorJournalSizeRefusal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var kv = new FakeKvClient();
        var journal = new FitzOperationalStore(kv, "kv://test/state/progress");
        var session = new OperationalSession(journal, new OperationalOptions
        {
            JournalRetryDelay = TimeSpan.FromMilliseconds(1)
        }, new EmptyApplicationTopology(), TimeProvider.System);
        await session.AcquireAsync(Target, ProcessorKinds.Projector, Settings, ProjectionCheckpoint.Start, ct);
        var native = new NativeStore();
        var events = await OperationalExecutionTests.EventsAsync();
        var runner = new ProjectorRunner(events);
        kv.RefuseWrite = (_, _, bytes) =>
            System.Text.Encoding.UTF8.GetString(bytes.Span).Contains("\"outcome\":\"committed\"", StringComparison.Ordinal)
                ? OperationalExecutionTests.FitzFrameRefusal()
                : null;

        // Act
        var error = await Record.ExceptionAsync(() => runner.RunAsync(session, Probe(native),
            ProjectionCheckpoint.Start, ct: deadline.Token).AsTask());

        // Assert
        Assert.False(Assert.IsType<ProcessorFailureException>(error).IsTransient);
        kv.RefuseWrite = null;
        var stored = (await journal.ReadAsync(Target, ct))!;
        var attempt = Assert.Single(stored.Attempts);
        Assert.Equal("journal_size_limit", attempt.FailureKind);
        Assert.Equal(OperationalAttemptOutcomes.CommittedCleanupFailed, attempt.Outcome);
        Assert.Equal(2, attempt.Sources.Count);
        Assert.Empty(attempt.Trace);
        Assert.Equal(attempt.Id, stored.Block!.AttemptId);
        Assert.Equal(await OperationalExecutionTests.TailAsync(events), stored.Checkpoint);
        Assert.Equal(native.Checkpoint.Cursor.Value, stored.Checkpoint);
        var replacement = new OperationalSession(journal, new OperationalOptions(), new EmptyApplicationTopology(),
            TimeProvider.System);
        await replacement.AcquireAsync(Target, ProcessorKinds.Projector, Settings, native.Checkpoint, ct);
        var api = new PortiaOperations(TestOperationalAuthorizer.Configuration(), journal, new OperationalOptions(),
            new EmptyApplicationTopology(), new TestOperationalAuthorizer(), null);
        var actor = TestOperationalAuthorizer.AdministratorActor(true);
        var plan = await api.PreviewRepairAsync(actor, Target, ct);
        Assert.Equal(RepairActions.Resume, plan.Action);
        _ = await api.ApproveRepairAsync(actor, Target, plan.Id, ct);
        _ = await api.ExecuteRepairAsync(actor, Target, plan.Id, ct);
        Assert.True(await replacement.PrepareAsync(native.Checkpoint, ct));
        _ = await runner.RunAsync(replacement, Probe(native), native.Checkpoint, ct: ct);
        Assert.Equal(2, native.Changes);
    }

    /// <summary>Projector confirmation evidence produces a block and its approved resume clearance.</summary>
    [Fact]
    public async Task ShouldQueueBlockAndApprovedResumeGivenProjectionCleanupFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var options = new OperationalOptions { BlockNotificationScopes = [Target.Scope] };
        var journal = new FitzOperationalStore(new FakeKvClient(), "kv://test/state/progress", options.BlockNotificationScopes);
        var native = new NativeStore { FailDispose = true };
        var session = new OperationalSession(journal, options, new EmptyApplicationTopology(), TimeProvider.System);
        await session.AcquireAsync(Target, ProcessorKinds.Projector, Settings, ProjectionCheckpoint.Start, ct);
        var events = await OperationalExecutionTests.EventsAsync();
        var api = new PortiaOperations(TestOperationalAuthorizer.Configuration(), journal, options,
            new EmptyApplicationTopology(), new TestOperationalAuthorizer(), null);
        var actor = TestOperationalAuthorizer.AdministratorActor(true);
        _ = await Record.ExceptionAsync(() => new ProjectorRunner(events)
            .RunAsync(session, Probe(native), ProjectionCheckpoint.Start, ct: ct).AsTask());
        var recorded = await journal.ClaimAsync(Target, TimeProvider.System.GetUtcNow(), ct);
        await journal.SettleAsync(Target, recorded!, null, ct);
        var plan = await api.PreviewRepairAsync(actor, Target, ct);
        _ = await api.ApproveRepairAsync(actor, Target, plan.Id, ct);
        _ = await api.ExecuteRepairAsync(actor, Target, plan.Id, ct);

        // Act
        var prepared = await session.PrepareAsync(native.Checkpoint, ct);

        // Assert
        Assert.True(prepared);
        Assert.Null(session.State.Block);
        Assert.Null(recorded!.Delivery.Clearance);
        Assert.Equal(typeof(IOException).FullName, recorded.Delivery.Notice.FailureDetail?.ExceptionType);
        Assert.Null(recorded.Delivery.Notice.FailureDetail?.Message);
        var cleared = await journal.ClaimAsync(Target, TimeProvider.System.GetUtcNow(), ct);
        Assert.Equal(recorded.Delivery.Notice, cleared!.Delivery.Notice);
        Assert.Equal(new OperationalBlockClearance(OperationalBlockClearanceReason.ApprovedResume, plan.Id),
            cleared.Delivery.Clearance);
    }

    /// <summary>A lost projector confirmation response leaves exactly one clearance for a confirmed repair.</summary>
    [Fact]
    public async Task ShouldQueueOneConfirmedRepairClearanceGivenLostProjectionConfirmationResponse()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var options = new OperationalOptions
        {
            BlockNotificationScopes = [Target.Scope],
            JournalRetryDelay = TimeSpan.FromMilliseconds(1)
        };
        var journal = new FitzOperationalStore(client, "kv://test/state/progress", options.BlockNotificationScopes);
        var native = new NativeStore { FailHandling = true };
        var session = new OperationalSession(journal, options, new EmptyApplicationTopology(), TimeProvider.System);
        await session.AcquireAsync(Target, ProcessorKinds.Projector, Settings, ProjectionCheckpoint.Start, ct);
        var events = await OperationalExecutionTests.EventsAsync();
        var runner = new ProjectorRunner(events);
        _ = await Record.ExceptionAsync(() => runner.RunAsync(session, Probe(native), ProjectionCheckpoint.Start, ct: ct)
            .AsTask());
        var recorded = await journal.ClaimAsync(Target, DateTimeOffset.UtcNow, ct);
        Assert.True(await journal.SettleAsync(Target, recorded!, null, ct));
        var api = new PortiaOperations(TestOperationalAuthorizer.Configuration(), journal, options,
            new EmptyApplicationTopology(), new TestOperationalAuthorizer(), null);
        var actor = TestOperationalAuthorizer.AdministratorActor(true);
        var plan = await api.PreviewRepairAsync(actor, Target, ct);
        _ = await api.ApproveRepairAsync(actor, Target, plan.Id, ct);
        _ = await api.ExecuteRepairAsync(actor, Target, plan.Id, ct);
        Assert.True(await session.PrepareAsync(ProjectionCheckpoint.Start, ct));
        native.FailHandling = false;
        native.AfterCommit = () => client.CommitAcknowledgementFailure = new IOException("confirmation response lost");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));

        // Act
        var checkpoint = await runner.RunAsync(session, Probe(native), ProjectionCheckpoint.Start, ct: deadline.Token);

        // Assert
        client.CommitAcknowledgementFailure = null;
        Assert.Equal(checkpoint.Cursor.Value, session.State.Checkpoint);
        Assert.Equal(2, native.Changes);
        Assert.Null(session.State.Block);
        var cleared = await journal.ClaimAsync(Target, DateTimeOffset.UtcNow, ct);
        Assert.Equal(recorded!.Delivery.Notice, cleared!.Delivery.Notice);
        Assert.Equal(new OperationalBlockClearance(OperationalBlockClearanceReason.ConfirmedRepair, plan.Id),
            cleared.Delivery.Clearance);
        Assert.True(await journal.SettleAsync(Target, cleared, null, ct));
        Assert.Null(await journal.ClaimAsync(Target, DateTimeOffset.UtcNow, ct));
    }

    /// <summary>A confirmed commit followed by cleanup failure resumes without reapplying any event.</summary>
    [Fact]
    public async Task ShouldResumeWithoutReplayGivenConfirmedProjectionAndCleanupFailure()
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var native = new NativeStore { FailDispose = true };
        var session = await SessionAsync(journal, ProjectionCheckpoint.Start);

        // Act
        var events = await OperationalExecutionTests.EventsAsync();

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() =>
            new ProjectorRunner(events).RunAsync(session, Probe(native), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken)
                .AsTask());
        Assert.Equal(ProcessorFailureStage.Disposing, failure.Stage);
        Assert.Equal("committed_cleanup_failed", Assert.Single(session.State.Attempts).Outcome);
        Assert.Equal(1, session.State.ConsecutiveFailures);
        Assert.Equal(await OperationalExecutionTests.TailAsync(events), native.Checkpoint.Cursor.Value);
        Assert.Equal(2, native.Changes);
        var api = new PortiaOperations(TestOperationalAuthorizer.Configuration(), journal, new OperationalOptions(),
            new EmptyApplicationTopology(), new TestOperationalAuthorizer(), null);
        var actor = TestOperationalAuthorizer.AdministratorActor(true);
        var plan = await api.PreviewRepairAsync(actor, Target, TestContext.Current.CancellationToken);
        Assert.Equal("resume", plan.Action);
        _ = await api.ApproveRepairAsync(actor, Target, plan.Id, TestContext.Current.CancellationToken);
        _ = await api.ExecuteRepairAsync(actor, Target, plan.Id, TestContext.Current.CancellationToken);
        Assert.True(await session.PrepareAsync(native.Checkpoint, TestContext.Current.CancellationToken));
        Assert.Equal("committed", (await api.VerifyRepairAsync(actor, Target, plan.Id, TestContext.Current.CancellationToken)).Status);
        _ = await new ProjectorRunner(events).RunAsync(session, Probe(native), native.Checkpoint, ct: TestContext.Current.CancellationToken);
        Assert.Equal(2, native.Changes);
    }

    /// <summary>A lost separate confirmation never causes a native projection checkpoint to rewind.</summary>
    [Fact]
    public async Task ShouldReloadAuthoritativeProgressGivenLostProjectionConfirmation()
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var native = new NativeStore();
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        native.AfterCommit = () =>
        {
            journal.Unavailable = true;
            committed.TrySetResult();
        };
        var session = await SessionAsync(journal, ProjectionCheckpoint.Start);
        var events = await OperationalExecutionTests.EventsAsync();
        using var interrupted = new CancellationTokenSource();
        var pending = new ProjectorRunner(events)
            .RunAsync(session, Probe(native), ProjectionCheckpoint.Start, ct: interrupted.Token).AsTask();

        // Act
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, native.OpenTransactions);
        Assert.False(pending.IsCompleted);
        await interrupted.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        journal.Unavailable = false;
        native.AfterCommit = null;
        var resumed = await SessionAsync(journal, native.Checkpoint);
        Assert.True(await resumed.PrepareAsync(native.Checkpoint, TestContext.Current.CancellationToken));
        _ = await new ProjectorRunner(events).RunAsync(resumed, Probe(native), native.Checkpoint, ct: TestContext.Current.CancellationToken);
        Assert.Equal(2, native.Changes);
        Assert.Equal(await OperationalExecutionTests.TailAsync(events), native.Checkpoint.Cursor.Value);
        Assert.Equal("indeterminate", Assert.Single(resumed.State.Attempts).Outcome);
    }

    /// <summary>A failing native commit reports its observed outcome and preserves confirmed progress.</summary>
    /// <param name="reportEvidence">Whether the store reports commit evidence to the runner.</param>
    /// <param name="confirmed">Whether the native commit was acknowledged.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ShouldRecordKnownOutcomeGivenFailureAfterNativeProjectionWrite(bool reportEvidence, bool confirmed)
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var reportedOutcome = confirmed ? ProjectionCommitOutcome.Committed : ProjectionCommitOutcome.Unconfirmed;
        var native = new NativeStore
        {
            AfterCommit = () => throw new IOException("projection completion failed"),
            ReportedOutcome = reportEvidence ? reportedOutcome : null
        };
        var session = await SessionAsync(journal, ProjectionCheckpoint.Start);
        var events = await OperationalExecutionTests.EventsAsync();

        // Act
        var exception = await Record.ExceptionAsync(() => new ProjectorRunner(events)
            .RunAsync(session, Probe(native), ProjectionCheckpoint.Start,
                ct: TestContext.Current.CancellationToken).AsTask());

        // Assert
        var diagnostic = Assert.IsType<ProcessorFailureException>(exception);
        Assert.Equal(!confirmed, diagnostic.CommitOutcomeUnknown);
        Assert.Equal(confirmed ? native.Checkpoint : ProjectionCheckpoint.Start, diagnostic.Checkpoint);
        var attempt = Assert.Single(session.State.Attempts);
        Assert.Equal(confirmed ? OperationalAttemptOutcomes.CommittedCleanupFailed : OperationalAttemptOutcomes.Indeterminate,
            attempt.Outcome);
        Assert.Equal(confirmed ? native.Checkpoint.Cursor.Value : ProjectionCheckpoint.Start.Cursor.Value, session.State.Checkpoint);
        Assert.Equal(ProjectionCheckpoint.Start.Cursor.Value, attempt.ExpectedCheckpoint);
        Assert.Equal(await OperationalExecutionTests.TailAsync(events), attempt.NextCheckpoint);
        Assert.Equal(await OperationalExecutionTests.TailAsync(events), native.Checkpoint.Cursor.Value);
        Assert.Equal(2, native.Changes);
    }

    /// <summary>
    ///     A confirmation that fails after the native commit is reported at the commit stage with the
    ///     checkpoint the repository already holds, not as a failure to read events from the old one.
    /// </summary>
    [Fact]
    public async Task ShouldReportCommittedCheckpointGivenOwnershipLostBeforeConfirmation()
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var native = new NativeStore();
        native.AfterCommit = () => _ = SessionAsync(journal, native.Checkpoint).GetAwaiter().GetResult();
        var session = await SessionAsync(journal, ProjectionCheckpoint.Start);
        var events = await OperationalExecutionTests.EventsAsync();

        // Act
        var exception = await Record.ExceptionAsync(() => new ProjectorRunner(events)
            .RunAsync(session, Probe(native), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(exception);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.Equal(native.Checkpoint, failure.Checkpoint);
        Assert.Equal(await OperationalExecutionTests.TailAsync(events), native.Checkpoint.Cursor.Value);
    }

    /// <summary>Lazy checkpoint loading must not resurrect an interrupted unit from before native progress.</summary>
    [Fact]
    public async Task ShouldIgnoreStaleInterruptedUnitGivenNativeProgressBetweenHandoffs()
    {
        // Arrange
        var store = new MemoryOperationalStore();
        var start = ProjectionCheckpoint.Start;
        var first = await SessionAsync(store, start);
        var events = await OperationalExecutionTests.EventsAsync();
        var record = await events.ReadAsync(Target.Identity.Pattern, EventCursor.Start, TestContext.Current.CancellationToken).FirstAsync(cancellationToken: TestContext.Current.CancellationToken);
        _ = await first.BeginAsync([record], start, TestContext.Current.CancellationToken);
        _ = await SessionAsync(store, start);
        var advanced = new ProjectionCheckpoint(record.NextCursor);
        _ = await SessionAsync(store, advanced);
        var replacement = new OperationalSession(store, new OperationalOptions(), new EmptyApplicationTopology(),
            TimeProvider.System);
        await replacement.AcquireAsync(Target, "projector", Settings, null, TestContext.Current.CancellationToken);

        // Act
        var ready = await replacement.PrepareAsync(advanced, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(ready);
        Assert.Null(replacement.InterruptedSources);
        Assert.Equal(advanced.Cursor.Value, replacement.State.Checkpoint);
    }

    /// <summary>The authoritative start cursor is distinct from a checkpoint that has not been loaded.</summary>
    [Fact]
    public async Task ShouldRecordStartGivenAuthoritativeEmptyCheckpoint()
    {
        // Arrange
        var store = new MemoryOperationalStore();
        _ = await SessionAsync(store, new ProjectionCheckpoint(new EventCursor("previous")));

        // Act
        var replacement = await SessionAsync(store, ProjectionCheckpoint.Start);

        // Assert
        Assert.Null(replacement.State.Checkpoint);
    }

    static async Task<OperationalSession> SessionAsync(MemoryOperationalStore store, ProjectionCheckpoint checkpoint)
    {
        var session = new OperationalSession(store,
            new OperationalOptions { JournalRetryDelay = TimeSpan.FromMilliseconds(1) },
            new EmptyApplicationTopology(), TimeProvider.System);
        await session.AcquireAsync(Target, "projector", Settings, checkpoint, default);
        return session;
    }

    internal static Projector Probe(NativeStore store) =>
        TestProcessors.Projector(new ProbeProjector(store), store, Target.Identity.Pattern, Target.Processor);

    internal sealed class ProbeProjector(NativeStore store) : IProjectorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            if (store.FailHandling)
                return ValueTask.FromResult(Result.Failure(RequestError.Validation("projection test refusal")));

            store.Staged++;
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class NativeStore : IProjectionStore
    {
        internal bool FailDispose { get; init; }
        internal bool FailHandling { get; set; }
        internal ProjectionCommitOutcome? ReportedOutcome { get; init; }
        internal Action? AfterCommit { get; set; }
        internal ProjectionCheckpoint Checkpoint { get; private set; }
        internal int Staged { get; set; }
        internal int Changes { get; private set; }
        internal int OpenTransactions { get; private set; }

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        ) => ValueTask.FromResult(Checkpoint);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
        {
            Assert.Equal(Checkpoint, context.Checkpoint);
            OpenTransactions++;
            var batch = new Batch(this);
            return ValueTask.FromResult<IProjectionBatch>(ReportedOutcome is { } outcome
                ? new ReportingBatch(batch, outcome)
                : batch);
        }

        sealed class ReportingBatch(Batch batch, ProjectionCommitOutcome outcome) : IProjectionBatch, IProjectionCommitEvidence
        {
            public ProjectionCommitOutcome CommitOutcome => outcome;

            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
                batch.CommitAsync(checkpoint, ct);

            public ValueTask DisposeAsync() => batch.DisposeAsync();
        }

        sealed class Batch(NativeStore store) : IProjectionBatch
        {
            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                store.Changes += store.Staged;
                store.Staged = 0;
                store.Checkpoint = checkpoint;
                store.AfterCommit?.Invoke();
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                store.OpenTransactions--;
                store.Staged = 0;
                return store.FailDispose
                    ? ValueTask.FromException(new IOException("cleanup"))
                    : ValueTask.CompletedTask;
            }
        }
    }
}
