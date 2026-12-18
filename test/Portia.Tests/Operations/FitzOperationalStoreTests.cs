namespace Cntryl.Portia;

/// <summary>Qualifies synchronous journaling and atomic completion against the Fitz transaction contract.</summary>
public sealed class FitzOperationalStoreTests
{
    static readonly OperationalTarget Target = new("reactor", "stream://tenant/orders/*",
        OperationalScope.ForTenant(new TenantId("tenant")));

    /// <summary>Once a worker has acquired a journal, starting a batch reads only its current head.</summary>
    [Fact]
    public async Task ShouldStartAttemptWithoutRereadingHistoryGivenAnUnchangedJournal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var journal = new FitzOperationalStore(client, "kv://test/state/progress");
        var clock = new ManualTestClock();
        var previousOwner = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var settings = new OperationalProcessingSettings(1, 1, 1, 1, 1);
        var topology = new EmptyApplicationTopology();
        var attempts = Enumerable.Range(0, 96).Select(_ =>
            new OperationalAttempt(Guid.NewGuid(), previousOwner, now, now, OperationalAttemptOutcomes.Committed,
                null, "next", [], [], "test", topology.Describe())).ToArray();
        var prior = new OperationalProcessorState(Target, ProcessorKinds.Reactor, previousOwner, 1, null,
            settings, attempts, null, [], [], [], 0, now);
        _ = await journal.CompareExchangeAsync(prior, 0, Guid.Empty, ct);
        var session = new OperationalSession(journal, new OperationalOptions(), topology, clock);
        await session.AcquireAsync(Target, ProcessorKinds.Reactor, settings, ProjectionCheckpoint.Start, ct);
        var events = new InMemoryEventStore();
        var stream = new EventStreamAddress("tenant", "orders", "one");
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(1), Uuid.CreateVersion4(), 1)], ct);
        var records = await events.ReadAsync(EventStreamPattern.ForPattern("tenant", "orders"), EventCursor.Start, ct)
            .ToArrayAsync(ct);
        var reads = 0;
        client.OnGet = () =>
        {
            reads++;
            return null;
        };

        // Act
        var attempt = await session.BeginAsync(records, ProjectionCheckpoint.Start, ct);
        var batchReads = reads;
        var committed = await journal.ReadAsync(Target, ct);

        // Assert
        Assert.Equal(attempts.Select(item => item.Id).Append(attempt), committed!.Attempts.Select(item => item.Id));
        Assert.Equal(OperationalAttemptOutcomes.Running, committed.Attempts[^1].Outcome);
        Assert.InRange(batchReads, 1, 3);
    }

    /// <summary>A known journal revision cannot authorize a completion after ownership changes.</summary>
    [Fact]
    public async Task ShouldFenceKnownRevisionGivenReplacementOwner()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var journal = new FitzOperationalStore(client, "kv://test/state/progress");
        var topology = new EmptyApplicationTopology();
        var clock = new ManualTestClock();
        var session = new OperationalSession(journal, new OperationalOptions(), topology, clock);
        var settings = new OperationalProcessingSettings(1, 1, 1, 1, 1);
        await session.AcquireAsync(Target, ProcessorKinds.Reactor, settings, ProjectionCheckpoint.Start, ct);
        var events = new InMemoryEventStore();
        var stream = new EventStreamAddress("tenant", "orders", "one");
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(1), Uuid.CreateVersion4(), 1)], ct);
        var records = await events.ReadAsync(EventStreamPattern.ForPattern("tenant", "orders"), EventCursor.Start, ct)
            .ToArrayAsync(ct);
        var started = await session.BeginAsync(records, ProjectionCheckpoint.Start, ct);
        var known = session.State;
        var next = Assert.Single(known.Attempts).NextCheckpoint;
        var stale = known with
        {
            Revision = known.Revision + 1,
            Checkpoint = next,
            Attempts = [known.Attempts[0] with { Outcome = OperationalAttemptOutcomes.Committed }]
        };
        var successor = new OperationalSession(new FitzOperationalStore(client, "kv://test/state/progress"),
            new OperationalOptions(), topology, clock);
        await successor.AcquireAsync(Target, ProcessorKinds.Reactor, settings, ProjectionCheckpoint.Start, ct);

        // Act
        var accepted = await ((IOwnedOperationalStore)journal).CommitOwnedAsync(stale, known, started, null, next, ct);

        // Assert
        Assert.False(accepted);
        Assert.Equal(ProjectionCheckpoint.Start, await journal.LoadAsync(Target.Identity, ct));
        var committed = await journal.ReadAsync(Target, ct);
        Assert.Equal(successor.State.OwnerSession, committed?.OwnerSession);
        Assert.Equal(OperationalAttemptOutcomes.Interrupted, Assert.Single(committed!.Attempts).Outcome);
    }

    /// <summary>Provider timeouts during the transactional reread use the same retry contract as batch reads.</summary>
    [Fact]
    public async Task ShouldClassifyProviderTimeoutGivenFactSnapshotRead()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var now = DateTimeOffset.UtcNow;
        var owner = Guid.NewGuid();
        var attempt = new OperationalAttempt(Guid.NewGuid(), owner, now, now, OperationalAttemptOutcomes.Committed,
            null, "next", [], [], "test", new ApplicationTopology([], [], "test"));
        var initial = new OperationalProcessorState(Target, "reactor", owner, 1, "next",
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [attempt], null, [], [], [], 0, now);
        _ = await store.CompareExchangeAsync(initial, 0, Guid.Empty, ct);
        var reads = 0;
        var timeout = new Cntryl.Fitz.RequestTimeoutException("snapshot timeout");
        client.OnGet = () => ++reads == 2 ? timeout : null;

        // Act
        var failure = await Record.ExceptionAsync(() => store.ReadAsync(Target, ct).AsTask());

        // Assert
        var translated = Assert.IsType<OperationalJournalTransientException>(failure);
        Assert.Same(timeout, translated.InnerException);
        Assert.Equal(2, reads);
    }

    /// <summary>Appending one attempt preserves the bytes of earlier attempts beyond one Fitz frame.</summary>
    [Fact]
    public async Task ShouldKeepEarlierFactsGivenJournalBeyondOneFrame()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var sources = Enumerable.Range(0, 512).Select(i =>
            new OperationalSource("stream://tenant/orders/" + new string('a', 250), Guid.NewGuid().ToString(),
                (ulong)i, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        OperationalAttempt Attempt() => new(Guid.NewGuid(), owner, now, now,
            OperationalAttemptOutcomes.Committed, null, "next", sources, [], "test",
            new ApplicationTopology([], [], "test"));
        var initial = new OperationalProcessorState(Target, "reactor", owner, 1, "next",
            new OperationalProcessingSettings(512, 4096, 3, 1, 1), Enumerable.Range(0, 8).Select(_ => Attempt()).ToArray(),
            null, [], [], [], 0, now);
        Assert.True(await store.CompareExchangeAsync(initial, 0, Guid.Empty, ct));
        var saved = client.Committed.ToDictionary(StringComparer.Ordinal);
        var next = initial with { Revision = 2, Attempts = [.. initial.Attempts, Attempt()] };

        // Act
        var advanced = await store.CompareExchangeAsync(next, initial.Revision, owner, ct);

        // Assert
        Assert.True(advanced);
        Assert.True(client.Committed.Values.Sum(bytes => bytes.Length) > FitzLimits.MaxFrameSize);
        Assert.All(client.Committed.Values, bytes => Assert.InRange(bytes.Length, 1, 512 * 1024));
        Assert.Equal(1, saved.Count(row => !ReferenceEquals(row.Value, client.Committed.GetValueOrDefault(row.Key))));
        var loaded = (await store.ReadAsync(Target, ct))!;
        Assert.Equal(next.Attempts.Select(a => a.Id), loaded.Attempts.Select(a => a.Id));
        Assert.All(loaded.Attempts, a => Assert.Equal(sources, a.Sources));
    }

    /// <summary>Rollback and acknowledgement loss leave exactly one committed set of fact parts.</summary>
    [Fact]
    public async Task ShouldReplaceAndRemoveFactRangesGivenFailedMultipartWriteAndLostAcknowledgement()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress", [], frameSize: 8192);
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var initial = new OperationalProcessorState(Target, "reactor", owner, 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [], null, [], [], [], 0, now);
        Assert.True(await store.CompareExchangeAsync(initial, 0, Guid.Empty, ct));
        var attempt = new OperationalAttempt(Guid.NewGuid(), owner, now, null, OperationalAttemptOutcomes.Running,
            null, "next", [], [], new string('a', 24000), new ApplicationTopology([], [], "test"));
        var next = initial with { Revision = 2, Attempts = [attempt] };
        var parts = 0;
        client.RefuseWrite = (_, key, _) => System.Text.Encoding.UTF8.GetString(key.Span).Contains("/d/a/",
            StringComparison.Ordinal) && ++parts == 2 ? OperationalExecutionTests.FitzFrameRefusal() : null;

        // Act
        var refused = await Record.ExceptionAsync(() => store.CompareExchangeAsync(next, 1, owner, ct).AsTask());

        // Assert
        Assert.IsType<OperationalJournalSizeException>(refused);
        Assert.Equal(1, (await store.ReadAsync(Target, ct))!.Revision);
        Assert.DoesNotContain(client.Committed.Keys, key => key.Contains("/d/a/", StringComparison.Ordinal));
        Assert.Empty(client.WriteLocks);
        client.RefuseWrite = null;
        client.CommitAcknowledgementFailure = new IOException("commit reply lost");
        var lost = await Record.ExceptionAsync(() => store.CompareExchangeAsync(next, 1, owner, ct).AsTask());
        Assert.IsType<IOException>(lost);
        client.CommitAcknowledgementFailure = null;
        Assert.False(await store.CompareExchangeAsync(next, 1, owner, ct));
        Assert.Equal(attempt.Coverage, Assert.Single((await store.ReadAsync(Target, ct))!.Attempts).Coverage);
        var shrunk = next with { Revision = 3, Attempts = [] };
        Assert.True(await store.CompareExchangeAsync(shrunk, 2, owner, ct));
        Assert.DoesNotContain(client.Committed.Keys, key => key.Contains("/d/a/", StringComparison.Ordinal)
                                                           || key.Contains("/r/a/", StringComparison.Ordinal));
        Assert.Empty((await store.ReadAsync(Target, ct))!.Attempts);
    }

    /// <summary>An idle owner expires completed facts at the retention configured by the application.</summary>
    [Fact]
    public async Task ShouldDeleteCompletedFactRangeGivenIdlePassAfterConfiguredRetention()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var clock = new ManualTestClock();
        var options = new OperationalOptions { CompletedRecordRetention = TimeSpan.FromDays(90) };
        var journal = new FitzOperationalStore(client, "kv://test/state/progress");
        var session = new OperationalSession(journal, options, new EmptyApplicationTopology(), clock);
        var records = await (await OperationalExecutionTests.EventsAsync())
            .ReadAsync(EventStreamPattern.ForPattern("test", "operational"), EventCursor.Start, ct).ToArrayAsync(ct);
        await session.AcquireAsync(Target, ProcessorKinds.Projector, new OperationalProcessingSettings(512, 4096, 3, 1, 1),
            ProjectionCheckpoint.Start, ct);
        _ = await session.BeginAsync(records, ProjectionCheckpoint.Start, ct);
        var checkpoint = new ProjectionCheckpoint(records[^1].NextCursor);
        await session.ConfirmProjectionAsync(checkpoint, ct);
        var committed = (await journal.ReadAsync(Target, ct))!;
        clock.Advance(TimeSpan.FromDays(89));
        Assert.True(await session.PrepareAsync(checkpoint, ct));
        Assert.Equal(committed.Revision, session.State.Revision);
        clock.Advance(TimeSpan.FromDays(2));

        // Act
        var ready = await session.PrepareAsync(checkpoint, ct);

        // Assert
        Assert.True(ready);
        Assert.Equal(committed.Revision + 1, session.State.Revision);
        Assert.Equal(committed.Checkpoint, session.State.Checkpoint);
        Assert.Empty((await journal.ReadAsync(Target, ct))!.Attempts);
        Assert.DoesNotContain(client.Committed.Keys, key => key.Contains("/d/a/", StringComparison.Ordinal));
    }

    /// <summary>Initial registration serializes writers to the shared scope index on one worker.</summary>
    [Fact]
    public async Task ShouldSerializeLocalIndexWritesGivenConcurrentGlobalRegistrations()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var firstPut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var puts = 0;
        client.BeforePut = async (_, _, _) =>
        {
            if (Interlocked.Increment(ref puts) == 1)
            {
                firstPut.SetResult();
                await releasePut.Task.WaitAsync(ct);
            }
        };
        var targets = Enumerable.Range(0, 16).Select(index => new OperationalTarget($"reactor-{index}",
            "stream://test/events/*", OperationalScope.Global)).ToArray();
        var now = DateTimeOffset.UtcNow;
        var settings = new OperationalProcessingSettings(1, 1, 1, 1, 1);
        OperationalProcessorState Initial(OperationalTarget target) => new(target, ProcessorKinds.Reactor,
            Guid.NewGuid(), 1, null, settings, [], null, [], [], [], 0, now);

        // Act
        var writes = targets.Select(target => store.CompareExchangeAsync(Initial(target), 0, Guid.Empty, ct).AsTask())
            .ToArray();
        await firstPut.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        releasePut.SetResult();
        var failures = await Task.WhenAll(writes.Select(async write => await Record.ExceptionAsync(() => write)));

        // Assert
        Assert.All(failures, Assert.Null);
        Assert.Equal(targets.Length, (await store.ListAsync(OperationalScope.Global, ct)).Count);
        Assert.Empty(client.WriteLocks);
    }

    /// <summary>Index conflicts, workload locks and stale revisions keep distinct store outcomes.</summary>
    [Fact]
    public async Task ShouldPreserveConflictCauseGivenIndexWorkloadAndRevisionRaces()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var conflict = new KvException("resource lock held", "TX_CONFLICT",
            domainCode: FitzErrorCodes.KvIsolationConflict);
        var client = new FakeKvClient { BeginFailure = conflict };
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var target = new OperationalTarget("reactor", "stream://test/events/*", OperationalScope.Global);
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var initial = new OperationalProcessorState(target, ProcessorKinds.Reactor, owner, 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [], null, [], [], [], 0, now);

        // Act
        var indexConflict = await Record.ExceptionAsync(() => store.CompareExchangeAsync(initial, 0, Guid.Empty, ct).AsTask());
        client.BeginFailure = null;
        var inserted = await store.CompareExchangeAsync(initial, 0, Guid.Empty, ct);
        client.BeginFailure = conflict;
        var workloadConflict = await Record.ExceptionAsync(() => store.CompareExchangeAsync(
            initial with { Revision = 2, ConsecutiveFailures = 1 }, 1, owner, ct).AsTask());
        client.BeginFailure = null;
        var staleRevision = await store.CompareExchangeAsync(initial, 0, Guid.Empty, ct);

        // Assert
        Assert.IsType<OperationalJournalIndexConflictException>(indexConflict);
        Assert.True(inserted);
        Assert.IsType<OperationalJournalWorkloadLockException>(workloadConflict);
        Assert.False(staleRevision);
        Assert.Single(await store.ListAsync(OperationalScope.Global, ct));
        Assert.Equal(1, (await store.ReadAsync(target, ct))!.Revision);
    }

    /// <summary>An expired incident discards its details without making a processing decision.</summary>
    [Fact]
    public async Task ShouldKeepBlockAndCheckpointGivenExpiredIncidentEvidence()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var clock = new ManualTestClock();
        var options = new OperationalOptions { IncidentEvidenceRetention = TimeSpan.FromDays(90) };
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var session = new OperationalSession(store, options, new EmptyApplicationTopology(), clock);
        await session.AcquireAsync(Target, ProcessorKinds.Reactor, new OperationalProcessingSettings(512, 4096, 3, 1, 1),
            ProjectionCheckpoint.Start, ct);
        var records = await (await OperationalExecutionTests.EventsAsync())
            .ReadAsync(EventStreamPattern.ForPattern("test", "operational"), EventCursor.Start, ct).ToArrayAsync(ct);
        _ = await session.BeginAsync(records, ProjectionCheckpoint.Start, ct);
        await session.RecordFailureAsync(new ProcessorFailureException(Target.Identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, error: RequestError.Validation("blocked")), null, ct);
        var blocked = (await store.ReadAsync(Target, ct))!;
        var ranges = client.Committed.Keys.Where(key => key.Contains("/d/a/", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(ranges);
        clock.Advance(TimeSpan.FromDays(89));
        Assert.False(await session.PrepareAsync(ProjectionCheckpoint.Start, ct));
        Assert.Equal(records.Length, Assert.Single(session.State.Attempts).Sources.Count);
        clock.Advance(TimeSpan.FromDays(2));

        // Act
        var ready = await session.PrepareAsync(ProjectionCheckpoint.Start, ct);

        // Assert
        Assert.False(ready);
        var latest = (await store.ReadAsync(Target, ct))!;
        Assert.Equal(blocked.Block, latest.Block);
        Assert.Equal(blocked.Checkpoint, latest.Checkpoint);
        var attempt = Assert.Single(latest.Attempts);
        Assert.Equal(OperationalAttemptOutcomes.Failed, attempt.Outcome);
        Assert.Empty(attempt.Sources);
        Assert.Empty(attempt.Trace);
        Assert.All(ranges, key => Assert.False(client.Committed.ContainsKey(key)));
    }

    /// <summary>A truncated fact or unsupported head must never appear as absent evidence.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("missing fact")]
    [InlineData("length")]
    [InlineData("version")]
    public async Task ShouldRejectInvalidOperationalEncodingGivenCorruptFacts(string corruption)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var attempt = new OperationalAttempt(Guid.NewGuid(), owner, now, null, OperationalAttemptOutcomes.Running,
            null, "next", [], [], "coverage", new ApplicationTopology([], [], "test"));
        var initial = new OperationalProcessorState(Target, "reactor", owner, 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [attempt], null, [], [], [], 0, now);
        Assert.True(await store.CompareExchangeAsync(initial, 0, Guid.Empty, ct));
        var part = Assert.Single(client.Committed.Keys, key => key.Contains("/d/a/", StringComparison.Ordinal));
        var head = System.Text.Encoding.UTF8.GetString(FitzOperationalStore.Key(Target).Span);

        switch (corruption)
        {
            case "missing":
                _ = client.Committed.Remove(part);
                break;
            case "missing fact":
                var reference = Assert.Single(client.Committed.Keys,
                    key => key.Contains("/r/a/", StringComparison.Ordinal));
                _ = client.Committed.Remove(reference);
                break;
            case "length":
                client.Committed[part] = [1];
                break;
            default:
                client.Committed[head] = "portia-operations-facts\0\x02"u8.ToArray();
                break;
        }

        // Act
        var rejected = await Record.ExceptionAsync(() => store.ReadAsync(Target, ct).AsTask());

        // Assert
        var exception = Assert.IsType<InvalidDataException>(rejected);
        Assert.Contains(corruption == "version" ? "unsupported" : "missing or inconsistent", exception.Message,
            StringComparison.Ordinal);
    }

    /// <summary>Unversioned values are rejected for both the journal and the scope index.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldRejectUnversionedOperationalRootGivenInlineJson(bool index)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var state = new OperationalProcessorState(Target, ProcessorKinds.Reactor, Guid.NewGuid(), 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [], null, [], [], [], 0, DateTimeOffset.UtcNow);
        Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));

        if (index)
        {
            var root = Assert.Single(client.Committed.Keys,
                key => key.StartsWith("operations-index-v1\0", StringComparison.Ordinal));
            client.Committed[root] = "[]"u8.ToArray();
        }
        else
        {
            var root = System.Text.Encoding.UTF8.GetString(FitzOperationalStore.Key(Target).Span);
            client.Committed[root] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(state,
                FitzJsonContext.Default.OperationalProcessorState);
        }

        // Act
        var failure = await Record.ExceptionAsync(() => index
            ? store.ListAsync(Target.Scope, ct).AsTask()
            : store.ReadAsync(Target, ct).AsTask());

        // Assert
        Assert.Contains("unsupported", Assert.IsType<InvalidDataException>(failure).Message, StringComparison.Ordinal);
    }

    /// <summary>A required control write that cannot fit produces a terminal configuration error.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldReportConfigurationErrorGivenNoRoomForJournalControlState(bool atAcquisition)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var session = new OperationalSession(store, new OperationalOptions { JournalRetryDelay = TimeSpan.FromMilliseconds(1) },
            new EmptyApplicationTopology(), TimeProvider.System);
        var settings = new OperationalProcessingSettings(512, 4096, 3, 1, 1);

        if (!atAcquisition)
            await AcquireAsync();

        var refusals = 0;
        client.RefuseWrite = (_, _, _) =>
        {
            refusals++;
            return OperationalExecutionTests.FitzFrameRefusal();
        };

        // Act
        var failure = await Record.ExceptionAsync(() => atAcquisition
            ? AcquireAsync().AsTask()
            : session.RecordFailureAsync(new IOException("original failure"), null, deadline.Token).AsTask());

        // Assert
        var configuration = Assert.IsType<OperationalJournalConfigurationException>(failure);
        Assert.Contains(atAcquisition ? "ownership acquisition" : "compact operational block", configuration.Message,
            StringComparison.Ordinal);
        Assert.Equal(atAcquisition ? 1 : 2, refusals);
        Assert.Null((await store.ReadAsync(Target, ct))?.Block);
        Assert.Empty(client.WriteLocks);

        ValueTask AcquireAsync() => session.AcquireAsync(Target, ProcessorKinds.Reactor, settings,
            ProjectionCheckpoint.Start, deadline.Token);
    }

    /// <summary>Only the committed write produces a delivery, including when its acknowledgement is lost.</summary>
    [Fact]
    public async Task ShouldPublishOneNoticeGivenFailedFencedAndUncertainBlockWrites()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var options = new OperationalOptions { BlockNotificationScopes = [Target.Scope] };
        var store = new FitzOperationalStore(client, "kv://test/state/progress", options.BlockNotificationScopes);
        var state = new OperationalProcessorState(Target, "reactor", Guid.NewGuid(), 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [], null, [], [], [], 0, DateTimeOffset.UnixEpoch);
        Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        var blocked = state with { Revision = 2, Block = new OperationalBlock(Guid.NewGuid(), 2) };
        var fenced = await store.CompareExchangeAsync(blocked, 1, Guid.NewGuid(), ct);
        client.CommitFailure = new IOException("commit rejected");
        var rejected = await Record.ExceptionAsync(() => store.CompareExchangeAsync(blocked, 1, state.OwnerSession, ct).AsTask());
        client.CommitFailure = null;
        var unpublished = await store.ClaimAsync(Target, DateTimeOffset.UtcNow, ct);
        client.CommitAcknowledgementFailure = new IOException("response lost");
        var lost = await Record.ExceptionAsync(() => store.CompareExchangeAsync(blocked, 1, state.OwnerSession, ct).AsTask());
        client.CommitAcknowledgementFailure = null;

        // Act
        var replay = await store.CompareExchangeAsync(blocked, 1, state.OwnerSession, ct);

        // Assert
        Assert.False(fenced);
        Assert.IsType<IOException>(rejected);
        Assert.Null(unpublished);
        Assert.IsType<IOException>(lost);
        Assert.False(replay);
        var claim = await store.ClaimAsync(Target, DateTimeOffset.UtcNow, ct);
        Assert.Equal(blocked.Block.AttemptId, claim!.Delivery.Notice.AttemptId);
        Assert.True(await store.SettleAsync(Target, claim, null, ct));
        Assert.Null(await store.ClaimAsync(Target, DateTimeOffset.UtcNow, ct));
    }

    /// <summary>Reactor progress, confirmation, and clearance share the same commit.</summary>
    [Fact]
    public async Task ShouldCommitClearanceWithCheckpointGivenMatchingReactorReceipt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var client = new FakeKvClient();
        var options = new OperationalOptions { BlockNotificationScopes = [Target.Scope] };
        var store = new FitzOperationalStore(client, "kv://test/state/progress", options.BlockNotificationScopes);
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var topology = new ApplicationTopology([], [], "unknown");
        var failed = new OperationalAttempt(Guid.NewGuid(), owner, now, now, "failed", null, "next",
            [], [], "unknown", topology);
        var running = failed with { Id = Guid.NewGuid(), Outcome = "running", CompletedAt = null };
        var state = new OperationalProcessorState(Target, "reactor", owner, 1, null,
            new OperationalProcessingSettings(1, 1, 1, 1, 1), [failed, running],
            new OperationalBlock(failed.Id, 1), [], [], [], 1, now);
        Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, ct));
        var record = await store.ClaimAsync(Target, now, ct);
        Assert.True(await store.SettleAsync(Target, record!, null, ct));
        var clearance = new OperationalBlockClearance(OperationalBlockClearanceReason.ConfirmedRepair, Guid.NewGuid());
        var next = state with
        {
            Revision = 2,
            Checkpoint = "next",
            Block = null,
            BlockClearance = clearance,
            Attempts = [running with { Outcome = "committed", CompletedAt = now }]
        };
        client.CommitFailure = new IOException("commit rejected");
        var rejected = await Record.ExceptionAsync(() =>
            store.CommitAsync(next, 1, owner, running.Id, null, "next", ct).AsTask());
        client.CommitFailure = null;
        var unpublished = await store.ClaimAsync(Target, now, ct);

        // Act
        var committed = await store.CommitAsync(next, 1, owner, running.Id, null, "next", ct);

        // Assert
        Assert.IsType<IOException>(rejected);
        Assert.Null(unpublished);
        Assert.True(committed);
        Assert.Equal("next", (await store.LoadAsync(Target.Identity, ct)).Cursor.Value);
        Assert.Null((await store.ReadAsync(Target, ct))!.Block);
        var delivery = await store.ClaimAsync(Target, now, ct);
        Assert.Equal(clearance, delivery!.Delivery.Clearance);
        Assert.Equal(record!.Delivery.Notice, delivery.Delivery.Notice);
    }

    /// <summary>Unfenced writes cannot replace authoritative operational progress.</summary>
    [Fact]
    public async Task ShouldPreserveProgressGivenUnfencedWriteAttempt()
    {
        // Arrange
        var client = new FakeKvClient();
        var checkpoints = new FitzKvCheckpointStore(client, "kv://test/state/progress", KvDurability.Sync);
        var checkpoint = new ProjectionCheckpoint(new EventCursor("opaque/not-a-number:99"));
        await checkpoints.SaveAsync(Target.Identity, checkpoint, TestContext.Current.CancellationToken);
        var operations = new FitzOperationalStore(client, "kv://test/state/progress");

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await operations.SaveAsync(Target.Identity, ProjectionCheckpoint.Start, TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal(checkpoint, await operations.LoadAsync(Target.Identity, TestContext.Current.CancellationToken));
    }

    /// <summary>A failed commit preserves both progress and running evidence, and rejects stale owners.</summary>
    [Fact]
    public async Task ShouldCommitReceiptAndCheckpointTogetherGivenOperationalState()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var owner = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var attempt = new OperationalAttempt(attemptId, owner, DateTimeOffset.UtcNow, null, "running", null,
            "opaque:next", [new OperationalSource("stream://tenant/orders/order", "event", 0, "opaque:next")], [],
            "unknown", new ApplicationTopology([], [], "unknown"));

        // Act
        var state = new OperationalProcessorState(Target, "reactor", owner, 1, null,
            new OperationalProcessingSettings(1, 1, 3, 1, 1), [attempt], null, [], [], [], 0, DateTimeOffset.UtcNow);

        // Assert
        Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty, TestContext.Current.CancellationToken));
        var next = state with
        {
            Revision = 2,
            Checkpoint = "opaque:next",
            Attempts =
            [
                attempt with
                {
                    Outcome = "committed", CompletedAt = DateTimeOffset.UtcNow
                }
            ]
        };
        Assert.False(await store.CommitAsync(next, 1, Guid.NewGuid(), attemptId, null, "opaque:next", TestContext.Current.CancellationToken));
        client.CommitFailure = new IOException("injected commit failure");
        _ = await Assert.ThrowsAsync<IOException>(() =>
            store.CommitAsync(next, 1, owner, attemptId, null, "opaque:next", TestContext.Current.CancellationToken).AsTask());
        client.CommitFailure = null;
        Assert.Equal(ProjectionCheckpoint.Start, await store.LoadAsync(Target.Identity, TestContext.Current.CancellationToken));
        Assert.Equal("running", Assert.Single((await store.ReadAsync(Target, TestContext.Current.CancellationToken))!.Attempts).Outcome);
        Assert.True(await store.CommitAsync(next, 1, owner, attemptId, null, "opaque:next", TestContext.Current.CancellationToken));
        Assert.Equal("opaque:next", (await store.LoadAsync(Target.Identity, TestContext.Current.CancellationToken)).Cursor.Value);
        Assert.Equal("committed", Assert.Single((await store.ReadAsync(Target, TestContext.Current.CancellationToken))!.Attempts).Outcome);
        Assert.All(client.Transactions.Where(t => t.Commits > 0), t => Assert.Equal(KvDurability.Sync, t.Durability));
        Assert.Empty(client.WriteLocks);
    }

    /// <summary>Tenant operational documents use independent Fitz resources.</summary>
    [Fact]
    public async Task ShouldDeriveIndependentResourcesGivenTenantJournals()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        _ = await store.ReadAsync(Target, TestContext.Current.CancellationToken);
        var firstRoute = client.LastTransaction.Route;
        var other = Target with
        {
            Pattern = "stream://other/orders/*",
            Scope = OperationalScope.ForTenant(new TenantId("other"))
        };

        // Act
        _ = await store.ReadAsync(other, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotEqual(firstRoute, client.LastTransaction.Route);
        Assert.Equal(FitzKvCheckpoints.WorkloadRoute("kv://test/state/progress", Target.Identity), firstRoute);
    }

    /// <summary>Listing operational state reads its matching resources in one Fitz KV batch.</summary>
    [Fact]
    public async Task ShouldBatchOperationalResourcesGivenScopeListing()
    {
        // Arrange
        var client = new FakeKvClient();
        var store = new FitzOperationalStore(client, "kv://test/state/progress");
        var other = Target with { Processor = "projector", Pattern = "stream://tenant/accounts/*" };
        var settings = new OperationalProcessingSettings(1, 1, 3, 1, 1);

        foreach (var target in new[] { Target, other })
        {
            var state = new OperationalProcessorState(target, "processor", Guid.Empty, 1, null,
                settings, [], null, [], [], [], 0, DateTimeOffset.UtcNow);
            Assert.True(await store.CompareExchangeAsync(state, 0, Guid.Empty,
                TestContext.Current.CancellationToken));
        }

        client.BatchRequestCounts.Clear();

        // Act
        var states = await store.ListAsync(Target.Scope, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, states.Count);
        Assert.Equal([2], client.BatchRequestCounts);
    }
}
