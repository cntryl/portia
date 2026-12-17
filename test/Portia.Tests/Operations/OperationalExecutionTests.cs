namespace Cntryl.Portia;

/// <summary>Exercises at-least-once execution with durable evidence and explicit recovery.</summary>
public sealed partial class OperationalExecutionTests
{
    static readonly OperationalTarget Target = new("operational-reactor", "stream://test/operational/*",
        OperationalScope.Global);

    static readonly OperationalProcessingSettings Settings = new(512, 4096, 1, TimeSpan.TicksPerMillisecond,
        TimeSpan.TicksPerSecond);

    /// <summary>A refused Fitz write durably blocks before effects start or before checkpoint commit.</summary>
    [Theory]
    [InlineData("running", 0)]
    [InlineData("committed", 2)]
    public async Task ShouldBlockAndRecoverGivenReactorJournalSizeRefusal(string outcome, int invocations)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var kv = new FakeKvClient();
        var journal = new FitzOperationalStore(kv, "kv://test/operations/progress", [Target.Scope]);
        var events = await EventsAsync();
        var effects = new Effects();
        var session = await SessionAsync(journal);
        kv.RefuseWrite = (_, _, bytes) =>
            System.Text.Encoding.UTF8.GetString(bytes.Span)
                .Contains($"\"outcome\":\"{outcome}\"", StringComparison.Ordinal)
                ? FitzFrameRefusal()
                : null;

        // Act
        var error = await Record.ExceptionAsync(() => new ReactorRunner(events)
            .RunAsync(session, Reactor(journal, effects), ProjectionCheckpoint.Start, ct: deadline.Token).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.False(failure.CommitOutcomeUnknown);
        Assert.False(failure.IsTransient);
        Assert.Equal(invocations, effects.Executions.Count);
        var identities = effects.Ids.ToHashSet();
        kv.RefuseWrite = null;
        var blocked = (await journal.ReadAsync(Target, ct))!;
        var attempt = Assert.Single(blocked.Attempts);
        Assert.Equal("journal_size_limit", attempt.FailureKind);
        Assert.Equal(OperationalAttemptOutcomes.Failed, attempt.Outcome);
        Assert.Empty(attempt.Trace);
        Assert.Equal(invocations, attempt.Sources.Count);
        Assert.Equal(attempt.Id, blocked.Block!.AttemptId);
        Assert.Equal(ProjectionCheckpoint.Start, await journal.LoadAsync(Target.Identity, ct));
        var notice = await journal.ClaimAsync(Target, DateTimeOffset.UtcNow, ct);
        Assert.Equal(attempt.FailureKind, notice!.Delivery.Notice.FailureKind);
        var replacement = await SessionAsync(journal);
        var api = Api(journal);
        var actor = TestOperationalAuthorizer.AdministratorActor(true);
        var plan = await api.PreviewRepairAsync(actor, Target, ct);
        _ = await api.ApproveRepairAsync(actor, Target, plan.Id, ct);
        _ = await api.ExecuteRepairAsync(actor, Target, plan.Id, ct);
        Assert.True(await replacement.PrepareAsync(ProjectionCheckpoint.Start, ct));
        var resumed = await new ReactorRunner(events).RunPassAsync(replacement, Reactor(journal, effects),
            ProjectionCheckpoint.Start, replacement.BoundOptions(ProjectionRunOptions.Default), ct);
        Assert.Equal(await TailAsync(events), resumed.Cursor.Value);
        Assert.Equal(2, effects.Ids.Count);
        Assert.Subset(effects.Ids, identities);
        Assert.Equal(invocations + 2, effects.Executions.Distinct().Count());
        Assert.Null((await journal.ReadAsync(Target, ct))!.Block);
    }

    internal static KvException FitzFrameRefusal() =>
        new("PUT frame too large: 4097 > 4096", "PUT_ERROR", domainCode: 8) { ErrorEffect = 0 };

    /// <summary>Resolution deletes detailed incident facts and retains the compact repair outcome.</summary>
    [Fact]
    public async Task ShouldReleaseIncidentDetailsGivenSuccessfulApprovedRetry()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var journal = new FitzOperationalStore(client, "kv://test/state/progress");
        var options = new OperationalOptions { IncidentEvidenceRetention = TimeSpan.FromDays(90) };
        var session = new OperationalSession(journal, options, new EmptyApplicationTopology(), TimeProvider.System);
        await session.AcquireAsync(Target, ProcessorKinds.Reactor, Settings, ProjectionCheckpoint.Start, ct);
        var effects = new Effects { Fail = true };
        var events = await EventsAsync();
        var runner = new ReactorRunner(events);
        var reactor = Reactor(journal, effects);
        var failed = await Record.ExceptionAsync(() => runner.RunAsync(session, reactor, ProjectionCheckpoint.Start,
            ct: ct).AsTask());
        Assert.IsType<ProcessorFailureException>(failed);
        var blocked = session.State.Block!.AttemptId;
        var api = new PortiaOperations(TestOperationalAuthorizer.Configuration(), journal, options,
            new EmptyApplicationTopology(), new TestOperationalAuthorizer(), null);
        var actor = TestOperationalAuthorizer.AdministratorActor(true);
        var plan = await api.PreviewRepairAsync(actor, Target, ct);
        _ = await api.ApproveRepairAsync(actor, Target, plan.Id, ct);
        _ = await api.ExecuteRepairAsync(actor, Target, plan.Id, ct);
        Assert.True(await session.PrepareAsync(ProjectionCheckpoint.Start, ct));
        effects.Fail = false;

        // Act
        var completed = await runner.RunPassAsync(session, reactor, ProjectionCheckpoint.Start,
            session.BoundOptions(ProjectionRunOptions.Default), ct);

        // Assert
        Assert.Equal(await TailAsync(events), completed.Cursor.Value);
        var state = (await journal.ReadAsync(Target, ct))!;
        Assert.Null(state.Block);
        var retired = state.Attempts.Single(attempt => attempt.Id == blocked);
        Assert.Empty(retired.Sources);
        Assert.Empty(retired.Trace);
        Assert.Empty(state.Plans);
        Assert.Empty(state.Approvals);
        Assert.DoesNotContain(client.Committed.Keys, key => key.Contains("/d/p/", StringComparison.Ordinal)
                                                           || key.Contains("/d/s/", StringComparison.Ordinal));
        var receipt = await api.VerifyRepairAsync(actor, Target, plan.Id, ct);
        Assert.Equal(OperationalRepairStatuses.Committed, receipt.Status);
        Assert.Equal(completed.Cursor.Value, receipt.Checkpoint);
    }

    /// <summary>A terminal block in one workload leaves another workload free to advance on the same source.</summary>
    [Fact]
    public async Task ShouldKeepIndependentWorkloadRunningGivenAnotherWorkloadBlocked()
    {
        // Arrange
        var journal = new Cntryl.Portia.Testing.InMemoryOperationalStore();
        var events = await EventsAsync();
        var blockedEffects = new Effects { Fail = true };
        var blockedSession = await SessionAsync(journal);
        var otherTarget = new OperationalTarget("independent-reactor", Target.Pattern, Target.Scope);
        var otherSession = new OperationalSession(journal, new OperationalOptions(), new EmptyApplicationTopology(),
            TimeProvider.System);
        await otherSession.AcquireAsync(otherTarget, "reactor", Settings, ProjectionCheckpoint.Start,
            TestContext.Current.CancellationToken);
        var otherEffects = new Effects();
        var otherReactor = TestProcessors.Reactor(new EffectReactor(otherEffects), journal, otherTarget.Identity.Pattern,
            otherTarget.Processor);
        otherReactor.BindWorkload(new WorkloadIdentity(otherTarget.Processor), otherTarget.Processor);

        // Act
        var blocked = await Record.ExceptionAsync(async () => await new ReactorRunner(events)
            .RunAsync(blockedSession, Reactor(journal, blockedEffects), ProjectionCheckpoint.Start,
                ct: TestContext.Current.CancellationToken));
        var otherCheckpoint = await new ReactorRunner(events).RunAsync(otherSession, otherReactor,
            ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken);

        // Assert
        _ = Assert.IsType<ProcessorFailureException>(blocked);
        Assert.NotNull((await journal.ReadAsync(Target, TestContext.Current.CancellationToken))!.Block);
        Assert.Null((await journal.ReadAsync(otherTarget, TestContext.Current.CancellationToken))!.Block);
        Assert.Equal(await TailAsync(events), otherCheckpoint.Cursor.Value);
        Assert.Equal(2, otherEffects.Executions.Count);
    }

    /// <summary>A restart preserves the block, and approved retry preserves effects and refreshes execution IDs.</summary>
    [Fact]
    public async Task ShouldRecoverOriginalBatchWithoutDuplicatingEarlierEffectGivenFailedReactor()
    {
        // Arrange
        var journal = new FitzOperationalStore(new FakeKvClient(), "kv://test/operations/progress");
        var events = await EventsAsync();
        var effects = new Effects { Fail = true };
        var first = await SessionAsync(journal);

        // Act
        var runner = new ReactorRunner(events);

        // Assert
        _ = await Assert.ThrowsAsync<ProcessorFailureException>(() =>
            runner.RunAsync(first, Reactor(journal, effects), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());
        Assert.Single(effects.Ids);
        var failed = (await journal.ReadAsync(Target, TestContext.Current.CancellationToken))!;
        Assert.NotNull(failed.Block);
        Assert.Equal(2, Assert.Single(failed.Attempts).Sources.Count);
        Assert.Equal(ProjectionCheckpoint.Start, await journal.LoadAsync(Target.Identity, TestContext.Current.CancellationToken));

        var restarted = await SessionAsync(journal);
        Assert.False(await restarted.PrepareAsync(ProjectionCheckpoint.Start, TestContext.Current.CancellationToken));
        var api = Api(journal);
        var agent = TestOperationalAuthorizer.AdministratorActor();
        var plan = await api.PreviewRepairAsync(agent, Target, TestContext.Current.CancellationToken);
        Assert.Equal("retry", plan.Action);
        _ = await api.ApproveRepairAsync(TestOperationalAuthorizer.AdministratorActor(true), Target, plan.Id, TestContext.Current.CancellationToken);
        var queued = await api.ExecuteRepairAsync(agent, Target, plan.Id, TestContext.Current.CancellationToken);
        Assert.Equal("queued", queued.Status);
        Assert.Equal(2, effects.Executions.Count);
        Assert.True(await restarted.PrepareAsync(ProjectionCheckpoint.Start, TestContext.Current.CancellationToken));
        effects.Fail = false;
        var committed = await new ReactorRunner(events).RunPassAsync(restarted, Reactor(journal, effects),
            ProjectionCheckpoint.Start, restarted.BoundOptions(ProjectionRunOptions.Default), TestContext.Current.CancellationToken);
        Assert.Equal(await TailAsync(events), committed.Cursor.Value);
        Assert.Equal(2, effects.Ids.Count);
        Assert.Equal(4, effects.Executions.Distinct().Count());
        var verification = await api.VerifyRepairAsync(agent, Target, plan.Id, TestContext.Current.CancellationToken);
        Assert.Equal("committed", verification.Status);
        Assert.Equal(committed.Cursor.Value, verification.Checkpoint);
        var evidence = (await journal.ReadAsync(Target, TestContext.Current.CancellationToken))!;
        Assert.Null(evidence.Block);
        Assert.Equal(2, evidence.Attempts.Count);
        Assert.Contains(evidence.Attempts[^1].Trace, e => e.Kind == "handler" && e.Outcome == "success");
        Assert.DoesNotContain("private failure", System.Text.Json.JsonSerializer.Serialize(evidence,
            FitzJsonContext.Default.OperationalProcessorState), StringComparison.Ordinal);
    }

    /// <summary>A replacement cannot widen a repair which the previous owner claimed but never began.</summary>
    [Fact]
    public async Task ShouldKeepBlockGivenRetryClaimedBeforeDurableStart()
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var first = await SessionAsync(journal);
        var events = await EventsAsync();
        var checkpoint = ProjectionCheckpoint.Start;
        var record = await events.ReadAsync(Target.Identity.Pattern, EventCursor.Start, TestContext.Current.CancellationToken).FirstAsync(cancellationToken: TestContext.Current.CancellationToken);
        _ = await first.BeginAsync([record], checkpoint, TestContext.Current.CancellationToken);
        await first.RecordFailureAsync(new ProcessorFailureException(Target.Identity, checkpoint,
            ProcessorFailureStage.Handling, error: RequestError.Validation("failed")), null, TestContext.Current.CancellationToken);
        var api = Api(journal);
        var actor = TestOperationalAuthorizer.AdministratorActor(true);
        var plan = await api.PreviewRepairAsync(actor, Target, TestContext.Current.CancellationToken);
        _ = await api.ApproveRepairAsync(actor, Target, plan.Id, TestContext.Current.CancellationToken);
        _ = await api.ExecuteRepairAsync(actor, Target, plan.Id, TestContext.Current.CancellationToken);
        Assert.True(await first.PrepareAsync(checkpoint, TestContext.Current.CancellationToken));

        // Act
        var replacement = await SessionAsync(journal);

        // Assert
        Assert.Equal(first.State.Block, replacement.State.Block);
        Assert.False(await replacement.PrepareAsync(checkpoint, TestContext.Current.CancellationToken));
        Assert.Equal("indeterminate", (await api.VerifyRepairAsync(actor, Target, plan.Id, TestContext.Current.CancellationToken)).Status);
        Assert.Single(replacement.State.Attempts);
    }

    /// <summary>Repeated ownership changes preserve the latest unfinished unit until processing resumes.</summary>
    [Fact]
    public async Task ShouldPreserveOriginalUnitGivenTwoHandoffsBeforeReplay()
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var first = await SessionAsync(journal);
        var events = await EventsAsync();
        var records = await events.ReadAsync(Target.Identity.Pattern, EventCursor.Start, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        var checkpoint = ProjectionCheckpoint.Start;
        _ = await first.BeginAsync([records[0]], checkpoint, TestContext.Current.CancellationToken);
        _ = await SessionAsync(journal);
        var replacement = await SessionAsync(journal);

        // Act
        var error = await Record.ExceptionAsync(async () => await replacement.BeginAsync(records, checkpoint, TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(1, replacement.BoundOptions(ProjectionRunOptions.Default).MaxBatchSize);
        Assert.Single(replacement.State.Attempts);
    }

    /// <summary>A lost commit acknowledgement is resolved by reading the atomic receipt.</summary>
    [Fact]
    public async Task ShouldResolveWithoutReplayGivenLostReactorCommitAcknowledgement()
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var checkpoints = new LostAcknowledgement(journal);
        var session = await SessionAsync(journal);
        var effects = new Effects();

        // Act
        _ = await new ReactorRunner(await EventsAsync())
            .RunAsync(session, Reactor(checkpoints, effects), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, effects.Executions.Count);
        Assert.Equal(1, checkpoints.Commits);
        Assert.Equal("committed", Assert.Single((await journal.ReadAsync(Target, TestContext.Current.CancellationToken))!.Attempts).Outcome);
    }

    /// <summary>A changed source set is rejected before any recovery handler starts.</summary>
    [Fact]
    public async Task ShouldRejectBeforeInvocationGivenChangedRecoverySources()
    {
        // Arrange
        var journal = new MemoryOperationalStore();

        // Act
        var first = await SessionAsync(journal);

        // Assert
        _ = await Assert.ThrowsAsync<ProcessorFailureException>(async () =>
            await new ReactorRunner(await EventsAsync()).RunAsync(first, Reactor(journal, new Effects { Fail = true }),
                ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());
        var session = await SessionAsync(journal);
        var api = Api(journal);
        var actor = TestOperationalAuthorizer.AdministratorActor(true);
        var plan = await api.PreviewRepairAsync(actor, Target, TestContext.Current.CancellationToken);
        _ = await api.ApproveRepairAsync(actor, Target, plan.Id, TestContext.Current.CancellationToken);
        _ = await api.ExecuteRepairAsync(actor, Target, plan.Id, TestContext.Current.CancellationToken);
        Assert.True(await session.PrepareAsync(ProjectionCheckpoint.Start, TestContext.Current.CancellationToken));
        var effects = new Effects();
        _ = await Assert.ThrowsAsync<ProcessorFailureException>(async () =>
            await new ReactorRunner(await EventsAsync())
                .RunAsync(session, Reactor(journal, effects), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());
        Assert.Empty(effects.Executions);
        Assert.NotNull((await journal.ReadAsync(Target, TestContext.Current.CancellationToken))!.Block);
    }

    /// <summary>Interrupted evidence survives automatic replay with stable effect identities.</summary>
    [Fact]
    public async Task ShouldPreserveInterruptedAttemptsGivenAutomaticReplaySucceeds()
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var events = await EventsAsync();
        var records = new List<DomainEventRecord>();

        await foreach (var record in events.ReadAsync(Target.Identity.Pattern, EventCursor.Start, TestContext.Current.CancellationToken))
            records.Add(record);

        var interrupted = await SessionAsync(journal);
        var originalId = await interrupted.BeginAsync(records, ProjectionCheckpoint.Start, TestContext.Current.CancellationToken);
        var resumed = await SessionAsync(journal);
        var effects = new Effects();
        _ = await new ReactorRunner(events).RunAsync(resumed, Reactor(journal, effects), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken);

        // Act
        var state = (await journal.ReadAsync(Target, TestContext.Current.CancellationToken))!;

        // Assert
        Assert.Equal("interrupted", state.Attempts.Single(a => a.Id == originalId).Outcome);
        Assert.Equal("committed", state.Attempts[^1].Outcome);
        Assert.NotEqual(interrupted.State.OwnerSession, state.OwnerSession);
    }

    /// <summary>Fitz stores starts synchronously and releases every journal lock before application code.</summary>
    [Fact]
    public async Task ShouldPersistStartBeforeInvokingGivenOutsideTransactionEffect()
    {
        // Arrange
        var client = new FakeKvClient();
        var journal = new FitzOperationalStore(client, "kv://test/operations/progress");

        // Act
        var session = await SessionAsync(journal);

        // Assert
        var effects = new Effects
        {
            Before = () =>
            {
                Assert.Empty(client.WriteLocks);
                Assert.All(client.Transactions.Where(t => t.Commits > 0),
                    t => Assert.Equal(KvDurability.Sync, t.Durability));
                Assert.Contains(client.Committed.Values, bytes => System.Text.Encoding.UTF8.GetString(bytes)
                    .Contains("\"outcome\":\"running\"", StringComparison.Ordinal));
            }
        };
        _ = await new ReactorRunner(await EventsAsync())
            .RunAsync(session, Reactor(journal, effects), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken);
        Assert.Equal(2, effects.Ids.Count);
    }

    /// <summary>Required journal outages pause all handler invocation until start evidence can persist.</summary>
    [Fact]
    public async Task ShouldPauseInvocationGivenRequiredJournalUnavailable()
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var clock = new ManualTestClock();
        OperationalJournalWait? observed = null;
        var session = new OperationalSession(journal, new OperationalOptions(), new EmptyApplicationTopology(), clock,
            wait => observed = wait);
        await session.AcquireAsync(Target, "reactor", Settings, ProjectionCheckpoint.Start, TestContext.Current.CancellationToken);
        var effects = new Effects();
        journal.Unavailable = true;
        var pending = new ReactorRunner(await EventsAsync())
            .RunAsync(session, Reactor(journal, effects), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask();

        // Act
        var delay = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(effects.Executions);
        Assert.False(pending.IsCompleted);
        Assert.Equal("attempt-start", observed?.Transition);
        Assert.Equal(nameof(IOException), observed?.Reason);
        Assert.NotNull(observed?.NextRetryAt);
        journal.Unavailable = false;
        clock.Advance(delay);
        _ = await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(2, effects.Ids.Count);
        Assert.Null(observed);
    }

    /// <summary>Ownership contention backs off with jitter and grows to a capped delay.</summary>
    [Fact]
    public async Task ShouldBackOffWithJitterGivenOwnershipAcquisitionContention()
    {
        // Arrange
        var clock = new ManualTestClock();
        var store = new ContendedOperationalStore(3);
        var observations = new List<OperationalJournalWait?>();
        var session = new OperationalSession(store, new OperationalOptions(), new EmptyApplicationTopology(), clock,
            observations.Add);
        var acquire = session.AcquireAsync(Target, "reactor", Settings, ProjectionCheckpoint.Start,
            TestContext.Current.CancellationToken).AsTask();
        var delays = new List<TimeSpan>();

        // Act
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var delay = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            delays.Add(delay);
            clock.Advance(delay);
        }

        await acquire.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.InRange(delays[0], TimeSpan.FromMilliseconds(500), TimeSpan.FromTicks(TimeSpan.TicksPerSecond - 1));
        Assert.InRange(delays[1], TimeSpan.FromSeconds(1), TimeSpan.FromTicks(TimeSpan.FromSeconds(2).Ticks - 1));
        Assert.InRange(delays[2], TimeSpan.FromSeconds(2), TimeSpan.FromTicks(TimeSpan.FromSeconds(4).Ticks - 1));
        var waits = observations.OfType<OperationalJournalWait>().ToArray();
        Assert.All(waits, wait => Assert.Equal("ownership-acquisition", wait.Transition));
        Assert.All(waits, wait => Assert.Equal("stale-revision", wait.Reason));
        Assert.Null(observations[^1]);
    }

    /// <summary>A fatal journal failure escapes acquisition without entering the transient retry loop.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldPropagateFatalFailureGivenJournalAcquisition(bool wrapped)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var fatal = new SyntheticOutOfMemoryException("synthetic fatal journal failure");
        Exception injected = wrapped ? new ProjectionConcurrencyException("journal failure", fatal) : fatal;
        var exchanges = 0;
        var waits = new List<OperationalJournalWait?>();
        var journal = new MemoryOperationalStore
        {
            BeforeExchange = () =>
            {
                exchanges++;

                if (exchanges == 1)
                    throw injected;

                return ValueTask.CompletedTask;
            }
        };
        var session = new OperationalSession(journal, new OperationalOptions(), new EmptyApplicationTopology(), clock,
            waits.Add);

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            var acquisition = session.AcquireAsync(Target, ProcessorKinds.Reactor, Settings, ProjectionCheckpoint.Start,
                ct).AsTask();

            if (!acquisition.IsCompleted)
                clock.Advance(await clock.WaitForDelayAsync(ct));

            await acquisition;
        });

        // Assert
        Assert.Same(injected, error);
        Assert.Equal(1, exchanges);
        Assert.Empty(waits);
        Assert.Null(await journal.ReadAsync(Target, ct));
    }

    /// <summary>A fatal failure outside the processor cannot leave the journal eligible for automatic retry.</summary>
    [Fact]
    public async Task ShouldBlockFatalFailureGivenRemainingJournalAttempts()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var journal = new MemoryOperationalStore();
        var session = new OperationalSession(journal, new OperationalOptions(), new EmptyApplicationTopology(),
            TimeProvider.System);
        await session.AcquireAsync(Target, ProcessorKinds.Reactor, Settings with { FailureAttemptLimit = 3 },
            ProjectionCheckpoint.Start, ct);
        var failure = new IOException("failed pass", new SyntheticOutOfMemoryException("fatal"));

        // Act
        await session.RecordFailureAsync(failure, null, ct);

        // Assert
        var state = (await journal.ReadAsync(Target, ct))!;
        var attempt = Assert.Single(state.Attempts);
        Assert.False(attempt.IsTransient);
        Assert.Equal(attempt.Id, state.Block?.AttemptId);
        Assert.Null(session.RetryAt);
    }

    /// <summary>Fatal exceptions stay terminal when processor layers wrap them.</summary>
    [Theory]
    [InlineData("memory")]
    [InlineData("stack")]
    [InlineData("program")]
    [InlineData("access")]
    public void ShouldClassifyWrappedFatalFailureAsPermanentGivenProcessorFailure(string kind)
    {
        // Arrange
#pragma warning disable CA2201 // Synthetic fatal exceptions exercise classification without runtime exhaustion.
        Exception fatal = kind switch
        {
            "memory" => new SyntheticOutOfMemoryException("synthetic memory failure"),
            "stack" => new InsufficientExecutionStackException(),
            "program" => new InvalidProgramException(),
            "access" => new SyntheticAccessViolationException(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
#pragma warning restore CA2201
        var wrapped = new InvalidOperationException("processor wrapper", fatal);
        var failure = new ProcessorFailureException(Target.Identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Reading, innerException: wrapped);

        // Act
        var isTransient = failure.IsTransient;

        // Assert
        Assert.False(isTransient);
    }

    /// <summary>Recognized Fitz pressure is retried after the failed transaction releases its resource.</summary>
    [Theory]
    [InlineData("busy")]
    [InlineData("backend")]
    [InlineData("connection")]
    [InlineData("request-timeout")]
    public async Task ShouldRetryTransientFitzFailureGivenJournalAcquisition(string kind)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var waits = new List<OperationalJournalWait?>();
        var transient = FitzTransientFailure(kind);
        var writes = 0;
        var client = new FakeKvClient
        {
            RefuseWrite = (_, _, _) => ++writes == 1 ? transient : null
        };
        var store = new FitzOperationalStore(client, "kv://test/operations/progress");
        var session = new OperationalSession(store,
            new OperationalOptions { JournalRetryDelay = TimeSpan.FromMilliseconds(1) },
            new EmptyApplicationTopology(), TimeProvider.System, waits.Add);

        // Act
        await session.AcquireAsync(Target, ProcessorKinds.Reactor, Settings, ProjectionCheckpoint.Start, ct);

        // Assert
        Assert.True(writes > 0);
        Assert.Equal(2, waits.Count);
        Assert.Equal(transient.GetType().Name, waits[0]?.Reason);
        Assert.Null(waits[1]);
        Assert.NotNull(await store.ReadAsync(Target, ct));
        Assert.Empty(client.WriteLocks);
    }

    /// <summary>Detached work from an earlier unit cannot appear as a child of the next attempt.</summary>
    [Fact]
    public async Task ShouldKeepTraceEvidenceOutOfNextAttemptGivenDetachedTrace()
    {
        // Arrange
        var journal = new MemoryOperationalStore();
        var session = await SessionAsync(journal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? detached = null;
        var effects = new Effects
        {
            During = async context =>
            {
                if (context.Trigger.Value == 1)
                {
                    detached = Task.Run(async () =>
                    {
                        await release.Task;
                        ProcessingObservation.Record("request", "detached-request", "earlier-unit", null, "success");
                    });
                }
                else
                {
                    release.SetResult();
                    await detached!;
                }
            }
        };

        // Act
        _ = await new ReactorRunner(await EventsAsync()).RunPassAsync(session, Reactor(journal, effects),
            ProjectionCheckpoint.Start, new ProjectionRunOptions { MaxBatchSize = 1 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, session.State.Attempts.Count);
        Assert.All(session.State.Attempts, attempt =>
        {
            Assert.DoesNotContain(attempt.Trace, entry => entry.Component == "detached-request");
            Assert.Contains("detached work unknown", attempt.Coverage, StringComparison.Ordinal);
        });
    }

    static PortiaOperations Api(IOperationalStore store) => new(TestOperationalAuthorizer.Configuration(), store,
        new OperationalOptions(),
        new EmptyApplicationTopology(), new TestOperationalAuthorizer(), null);

    static Exception FitzTransientFailure(string kind) => kind switch
    {
        "busy" => new KvException("KV is busy", "KV_BUSY", domainCode: FitzErrorCodes.KvBusy),
        "backend" => new KvException("KV backend unavailable", "KV_BACKEND",
            domainCode: FitzErrorCodes.KvBackendError),
        "connection" => new ConnectionException("connection lost"),
        "request-timeout" => new RpcException("request timed out", "RPC_TIMEOUT", status: null,
            domainCode: FitzErrorCodes.RpcTimeout),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    static async Task<OperationalSession> SessionAsync(IOperationalStore store)
    {
        var session = new OperationalSession(store,
            new OperationalOptions { JournalRetryDelay = TimeSpan.FromMilliseconds(1) },
            new EmptyApplicationTopology(), TimeProvider.System);
        var checkpoint = await ((IProjectionCheckpointStore)store).LoadAsync(Target.Identity);
        await session.AcquireAsync(Target, "reactor", Settings, checkpoint, default);
        return session;
    }

    internal static Reactor Reactor(IProjectionCheckpointStore checkpoints, Effects effects)
    {
        var reactor = TestProcessors.Reactor(new EffectReactor(effects), checkpoints, Target.Identity.Pattern,
            Target.Processor);
        reactor.BindWorkload(new WorkloadIdentity(Target.Processor), Target.Processor);
        return reactor;
    }

    internal static async Task<string?> TailAsync(InMemoryEventStore events) =>
        (await events.GetTailCursorAsync(EventStreamPattern.ForPattern("test", "operational"))).Value;

    internal static async Task<InMemoryEventStore> EventsAsync()
    {
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        DomainEvent[] changes = [new ValueChanged(1), new ValueChanged(2)];

        for (var i = 0; i < changes.Length; i++)
        {
            changes[i].AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, (ulong)i + 1,
                DateTimeOffset.UtcNow));
        }

        await events.AppendAsync(new EventStreamAddress("test", "operational", id.ToString()), 0, changes);
        return events;
    }

    internal sealed class Effects
    {
        internal HashSet<Uuid> Ids { get; } = [];
        internal List<Uuid> Executions { get; } = [];
        internal bool Fail { get; set; }
        internal Action? Before { get; init; }
        internal Func<IReactorContext<ValueChanged>, Task>? During { get; init; }
    }

    sealed class SyntheticOutOfMemoryException(string message) : OutOfMemoryException(message);

    sealed class SyntheticAccessViolationException() : AccessViolationException();

    // A batch reactor: one durable attempt covers every event in the committed batch.
    internal sealed class EffectReactor(Effects effects) : IBatchReactorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<ValueChanged>> contexts, CancellationToken ct)
        {
            foreach (var context in contexts)
            {
                effects.Before?.Invoke();

                if (effects.During is { } during)
                    await during(context);

                effects.Executions.Add(context.ExecutionId);

                if (effects.Fail && context.Trigger.Value == 2)
                    return Result.Failure(new RequestError(RequestErrorKind.Validation, "private failure"));

                _ = effects.Ids.Add(context.CreateEffectId("effect"));
            }

            return Result.Success;
        }
    }

    sealed class LostAcknowledgement(MemoryOperationalStore store) : IOperationalReactionCheckpointStore
    {
        internal int Commits { get; private set; }

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            store.LoadAsync(identity, ct);

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public async ValueTask<bool> CommitAsync(
            OperationalProcessorState replacement,
            long expectedRevision,
            Guid ownerSession,
            Guid attemptId,
            string? expectedCheckpoint,
            string? nextCheckpoint,
            CancellationToken ct = default
        )
        {
            var result = await store.CommitAsync(replacement, expectedRevision, ownerSession, attemptId,
                expectedCheckpoint, nextCheckpoint, ct);
            Commits++;
            throw new IOException(result ? "acknowledgement lost" : "unexpected conflict");
        }
    }

    sealed class ContendedOperationalStore(int refusals) : IOperationalStore
    {
        int _refusals = refusals;
        OperationalProcessorState? _state;

        public ValueTask<OperationalProcessorState?> ReadAsync(OperationalTarget target, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_state);
        }

        public ValueTask<IReadOnlyList<OperationalProcessorState>> ListAsync(
            OperationalScope scope,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<OperationalProcessorState> result = _state is { Target.Scope: var ownerScope } && ownerScope == scope
                ? [_state]
                : [];
            return ValueTask.FromResult(result);
        }

        public ValueTask<bool> CompareExchangeAsync(
            OperationalProcessorState replacement,
            long expectedRevision,
            Guid expectedOwner,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();

            if (_refusals > 0)
            {
                _refusals--;
                return ValueTask.FromResult(false);
            }

            _state = replacement;
            return ValueTask.FromResult(true);
        }
    }
}
