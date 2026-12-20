// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112
using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;
using Cntryl.Cassie.Diagnostics;
using Microsoft.Extensions.Hosting;


namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>Initialization does not introduce a second fence beside existing version metadata.</summary>
    [Fact]
    public async Task ShouldRejectLegacyVersionTableGivenUppercaseHash()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(database.Checkpoints)))[..32];
        var legacy = $"\"portia_versions_{hash}\"";
        await using var cleanup = new TypedTableCleanup(connection, legacy);
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TABLE {legacy} (identity TEXT PRIMARY KEY, requested BIGINT NOT NULL, binding TEXT NOT NULL, "
            + "active BIGINT NOT NULL, prepared BIGINT NOT NULL, target TEXT NOT NULL, owner TEXT NOT NULL, "
            + "fence BIGINT NOT NULL, write_count BIGINT NOT NULL, reached BOOLEAN NOT NULL)";
        _ = await command.ExecuteNonQueryAsync(ct);

        // Act
        var failure = await Record.ExceptionAsync(() => database.Persistence.InitializeVersionsAsync(ct).AsTask());

        // Assert
        var error = Assert.IsType<NotSupportedException>(failure);
        Assert.Contains(legacy, error.Message, StringComparison.Ordinal);
        command.CommandText = $"SELECT COUNT(*) FROM information_schema.tables WHERE table_name = 'portia_versions_{hash.ToLowerInvariant()}'";
        Assert.Equal(0L, await command.ExecuteScalarAsync(ct));
    }

    /// <summary>Renaming quiesced metadata retains the version identity and its fence.</summary>
    [Fact]
    public async Task ShouldPreserveMetadataGivenQuiescedVersionTableRename()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await database.Persistence.InitializeVersionsAsync(ct);
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(database.Checkpoints)))[..32];
        var legacy = $"\"portia_versions_{hash}\"";
        await using var cleanup = new TypedTableCleanup(connection, legacy);
        await using var command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO {database.Persistence.VersionTable} "
            + "(identity, requested, model_version, binding, active, prepared, target, owner, fence, write_count, reached) "
            + "VALUES ('retained', 2, 2, 'accounts', 2, 2, '', 'owner', 7, 9, TRUE)";
        _ = await command.ExecuteNonQueryAsync(ct);
        command.CommandText = $"ALTER TABLE {database.Persistence.VersionTable} RENAME TO {legacy}";
        _ = await command.ExecuteNonQueryAsync(ct);
        using var reopened = new CassieProjectionDatabase(database.Source, database.Checkpoints);

        // Act
        command.CommandText = $"ALTER TABLE {legacy} RENAME TO {reopened.VersionTable}";
        _ = await command.ExecuteNonQueryAsync(ct);
        await reopened.InitializeVersionsAsync(ct);

        // Assert
        command.CommandText = $"SELECT fence FROM {reopened.VersionTable} WHERE identity = 'retained' AND active = 2 AND write_count = 9";
        Assert.Equal(7L, await command.ExecuteScalarAsync(ct));
    }

    /// <summary>A new schema replaces the same table and serves reads only after replay reaches the captured source end.</summary>
    [Fact]
    public async Task ShouldActivateOnlyAfterReplayGivenNewProjectionVersion()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")));
        var stream = new EventStreamAddress("versioned-" + Uuid.CreateVersion4(), "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var account = Uuid.CreateVersion4();
        await events.AppendAsync(stream, 0,
            [DomainEventSeed.Attach(new ValueChanged(500), account, 1),
                DomainEventSeed.Attach(new ValueChanged(625), account, 2)], ct);
        var runner = new ProjectorRunner(events);
        await using var v1 = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1));
        await using var v2 = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2));
        var second = new ProjectionRunOptions { MaxEventsPerPass = 1 };
        var v1Projector = Bind(v1);
        var v2Projector = Bind(v2);
        var v1Progress = await runner.RunAsync(v1Projector, ProjectionCheckpoint.Start,
            ProjectionRunOptions.Default, ct);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admittedRead = v1.ReadAsync(ct, async token =>
        {
            admitted.SetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        }).AsTask();
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        var unrelated = Identity(stream.Realm);
        await using var unrelatedStore = new AccountRepository(database);
        var unrelatedCheckpoint = await runner.RunAsync(Adapt(unrelatedStore, unrelated), ProjectionCheckpoint.Start, ct: ct);

        // Act
        var firstPass = await runner.RunAsync(v2Projector, ProjectionCheckpoint.Start, second, ct);
        var whileReplaying = await v2.ReadAsync(ct);
        var previous = await v1.ReadAsync(ct);
        await events.AppendAsync(stream, 2, [DomainEventSeed.Attach(new ValueChanged(700), account, 3)], ct);
        var secondPass = await runner.RunAsync(v2Projector, firstPass, second, ct);
        var afterActivation = await v2.ReadAsync(ct);
        var superseded = await v1.ReadAsync(ct);
        resume.SetResult();
        var racedRead = await admittedRead;
        var continued = await runner.RunAsync(v2Projector, secondPass, second, ct);
        await using var reopened = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2));
        var restarted = await runner.RunAsync(Bind(reopened), continued, second, ct);

        // Assert
        Assert.NotEqual(ProjectionCheckpoint.Start, firstPass);
        var replayError = Assert.IsType<RequestError>(whileReplaying.Error);
        Assert.Equal(RequestErrorKind.Unavailable, replayError.Kind);
        Assert.True(replayError.IsTransient);
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>(previous.Error).Kind);
        Assert.Equal(625L, afterActivation.Value);
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>(racedRead.Error).Kind);
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>(superseded.Error).Kind);
        Assert.Equal(v1Progress, secondPass);
        Assert.NotEqual(secondPass, continued);
        Assert.Equal(continued, restarted);
        Assert.Equal(700L, (await reopened.ReadAsync(ct)).Value);
        Assert.Equal(unrelatedCheckpoint, await unrelatedStore.LoadCheckpointAsync(unrelated, ct));
        Assert.Equal(new AccountReadModel(account.ToString(), 1_125),
            await unrelatedStore.GetAsync(unrelated, account.ToString(), ct));

        Projector Bind(VersionedAccountRepository store) =>
            ProjectorDispatch<VersionedAccountProjector>.Create(new VersionedAccountProjector(store), store, store.BoundIdentity);
    }

    /// <summary>Rollback builds the earlier schema in a newer generation and keeps stale owners fenced.</summary>
    [Fact]
    public async Task ShouldServeCompatibleReadersGivenEarlierModelInFreshGeneration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")));
        var stream = new EventStreamAddress("versioned-rollback-" + Uuid.CreateVersion4(), "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var declaration = new ProjectorIdentity("VersionedAccounts", pattern);
        var account = Uuid.CreateVersion4();
        await events.AppendAsync(stream, 0,
            [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        var runner = new ProjectorRunner(events);
        await using var initial = new VersionedAccountRepository(database,
            CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1));
        await using var updated = new VersionedAccountRepository(database,
            CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2));
        await using var rollback = new VersionedAccountRepository(database,
            declaration.ForVersion(1, ProjectionRebuildStrategy.InPlace, generation: 3));
        _ = await runner.RunAsync(Bind(initial), ProjectionCheckpoint.Start, ct: ct);
        _ = await runner.RunAsync(Bind(updated), ProjectionCheckpoint.Start, ct: ct);
        await events.AppendAsync(stream, 1,
            [DomainEventSeed.Attach(new ValueChanged(950), account, 2)], ct);

        // Act
        var rebuilt = await runner.RunAsync(Bind(rollback), ProjectionCheckpoint.Start, ct: ct);
        var pinned = await initial.ReadAsync(ct);
        var incompatible = await updated.ReadAsync(ct);
        var stale = await Record.ExceptionAsync(() =>
            runner.RunAsync(Bind(updated), ProjectionCheckpoint.Start, ct: ct).AsTask());

        // Assert
        Assert.Equal(await events.GetTailCursorAsync(pattern, ct), rebuilt.Cursor);
        Assert.Equal("version:3", rollback.BoundIdentity.RebuildId);
        Assert.Equal(950L, pinned.Value);
        Assert.Equal(RequestErrorKind.Unavailable, incompatible.Error?.Kind);
        Assert.IsType<ProjectionConcurrencyException>(stale);

        Projector Bind(VersionedAccountRepository store) =>
            ProjectorDispatch<VersionedAccountProjector>.Create(new VersionedAccountProjector(store), store, store.BoundIdentity);
    }

    /// <summary>A projection must confirm the previous source before replacing its tables.</summary>
    [Fact]
    public async Task ShouldRefuseRebuildGivenDifferentEventAtPriorCheckpointOffset()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var original = new InMemoryEventStore();
        var restored = new InMemoryEventStore();
        var stream = new EventStreamAddress("versioned-restored", "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var account = Uuid.CreateVersion4();
        await original.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        await restored.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(975), account, 1)], ct);
        await using var initial = new VersionedAccountRepository(database,
            CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1));
        await using var replacement = new VersionedAccountRepository(database,
            CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2));
        _ = await new ProjectorRunner(original).RunAsync(Bind(initial), ProjectionCheckpoint.Start, ct: ct);

        // Act
        var failure = await Record.ExceptionAsync(() =>
            new ProjectorRunner(new RestoredSource(original, restored)).RunAsync(Bind(replacement), ProjectionCheckpoint.Start, ct: ct).AsTask());

        // Assert
        Assert.Contains("source history", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
        Assert.Equal(500L, await ReadLegacyBalanceAsync(database, ct));

        Projector Bind(VersionedAccountRepository store) =>
            ProjectorDispatch<VersionedAccountProjector>.Create(new VersionedAccountProjector(store), store, store.BoundIdentity);
    }

    /// <summary>A prepared generation preserves its checkpoint when the retained source is replaced before replay.</summary>
    [Fact]
    public async Task ShouldRefuseReplayGivenPreparedGenerationAndReplacedTarget()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var original = new InMemoryEventStore();
        var restored = new InMemoryEventStore();
        var stream = new EventStreamAddress("replaced-prepared-source", "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var identity = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2);
        var account = Uuid.CreateVersion4();
        await original.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        await restored.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(975), account, 1)], ct);
        await using var prepared = new VersionedAccountRepository(database, identity);
        await ((IVersionedProjectionStore)prepared).PrepareVersionAsync(identity, 2, new ProjectionVersionOwner(), original, ct);
        await using var resumed = new VersionedAccountRepository(database, identity);
        var projected = 0;
        var projector = ProjectorDispatch<VersionedAccountProjector>.Create(
            new VersionedAccountProjector(resumed, () => projected++), resumed, identity);

        // Act
        var failure = await Record.ExceptionAsync(() => new ProjectorRunner(new RestoredSource(original, restored))
            .RunAsync(projector, ProjectionCheckpoint.Start, ct: ct).AsTask());

        // Assert
        Assert.Equal(0, projected);
        Assert.Contains("source history", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
        Assert.Equal(ProjectionCheckpoint.Start, await resumed.LoadCheckpointAsync(identity, ct));
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>((await resumed.ReadAsync(ct)).Error).Kind);
    }

    /// <summary>A new owner can recover preparation and activation receipts after a native commit loses its reply.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRecoverVersionGivenLostCommitReply(bool duringPreparation)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var events = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("lost-version-reply", "accounts");
        var identity = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2);
        var start = ProjectionCheckpoint.Start;
        var schemaAttempts = 0;
        await using var first = new VersionedAccountRepository(database, identity, ObserveSchema);
        await using var successor = new VersionedAccountRepository(database, identity, ObserveSchema);
        var firstStore = (IVersionedProjectionStore)first;
        var successorStore = (IVersionedProjectionStore)successor;
        var firstOwner = new ProjectionVersionOwner();
        await database.Persistence.InitializeVersionsAsync(ct);

        if (!duringPreparation)
            await firstStore.PrepareVersionAsync(identity, 2, firstOwner, events, ct);

        using var trace = new Activity(nameof(ShouldRecoverVersionGivenLostCommitReply)).SetIdFormat(ActivityIdFormat.W3C).Start();
        var lost = new IOException("Lost the version commit reply.");
        var armed = 1;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source == CassieDiagnostics.ActivitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == trace.TraceId && activity.OperationName == "cassie.transaction.commit" &&
                    Interlocked.Exchange(ref armed, 0) == 1)
                {
                    throw lost;
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        // Act
        var failure = await Record.ExceptionAsync(duringPreparation
            ? () => firstStore.PrepareVersionAsync(identity, 2, firstOwner, events, ct).AsTask()
            : () => firstStore.ActivateVersionAsync(start, true, ct).AsTask());
        var receipt = await ReadReceiptAsync();
        var beforeRecovery = await successor.ReadAsync(ct);
        await successorStore.PrepareVersionAsync(identity, 2, new ProjectionVersionOwner(), events, ct);
        await successorStore.ActivateVersionAsync(start, true, ct);

        // Assert
        Assert.Same(lost, failure);
        Assert.Equal((2L, 2L, duringPreparation ? 0L : 2L, firstOwner.Id, 1L), receipt);
        Assert.Equal(!duringPreparation, beforeRecovery.IsSuccess);
        Assert.Equal(1, schemaAttempts);
        Assert.Equal(start, await successor.LoadCheckpointAsync(identity, ct));
        var afterRecovery = await successor.ReadAsync(ct);
        Assert.True(afterRecovery.IsSuccess);
        Assert.Equal(0L, afterRecovery.Value);

        ValueTask ObserveSchema(CancellationToken _)
        {
            schemaAttempts++;
            return ValueTask.CompletedTask;
        }

        async ValueTask<(long Requested, long Prepared, long Active, string Owner, long Fence)> ReadReceiptAsync()
        {
            await using var connection = await database.Source.OpenConnectionAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT requested, prepared, active, owner, fence FROM {database.Persistence.VersionTable}";
            await using var row = await command.ExecuteReaderAsync(ct);
            Assert.True(await row.ReadAsync(ct));
            return (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetString(3), row.GetInt64(4));
        }
    }

    /// <summary>A conversion failure during a version change is reported as temporary unavailability.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportUnavailableGivenConversionFailureDuringVersionChange(bool json)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        var pattern = EventStreamPattern.ForPattern("projection-conversion-" + Uuid.CreateVersion4(), "accounts");
        var first = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1);
        var second = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2);
        await using var v1 = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1));
        await using var v2 = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2));
        await ((IVersionedProjectionStore)v1).PrepareVersionAsync(first, 1, new ProjectionVersionOwner(), events, ct);
        await ((IVersionedProjectionStore)v1).ActivateVersionAsync(ProjectionCheckpoint.Start, true, ct);
        Exception decodeError = json ? new JsonException("Could not decode the projection row.")
            : new FormatException("Could not decode the projection row.");
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var healthyFailure = await Record.ExceptionAsync(() =>
            v1.ReadAsync(ct, _ => ValueTask.FromException(decodeError)).AsTask());
        var inFlight = v1.ReadAsync(ct, async token =>
        {
            admitted.SetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            throw decodeError;
        }).AsTask();
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        try
        {
            await ((IVersionedProjectionStore)v2).PrepareVersionAsync(second, 2, new ProjectionVersionOwner(), events, ct);
            await ((IVersionedProjectionStore)v2).ActivateVersionAsync(ProjectionCheckpoint.Start, true, ct);
        }
        finally
        {
            resume.SetResult();
        }

        var raced = await inFlight;

        // Assert
        Assert.Same(decodeError, healthyFailure);
        var error = Assert.IsType<RequestError>(raced.Error);
        Assert.Equal(RequestErrorKind.Unavailable, error.Kind);
        Assert.True(error.IsTransient);
    }

    /// <summary>A missing source offset keeps the last physical model intact and the new version unavailable.</summary>
    [Fact]
    public async Task ShouldPreserveTableGivenMissingSourceHistory()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")));
        var first = new EventStreamAddress("projection-gap-" + Uuid.CreateVersion4(), "accounts", "first");
        var second = new EventStreamAddress(first.Realm, first.Area, "second");
        var pattern = EventStreamPattern.ForPattern(first.Realm, first.Area);
        var runner = new ProjectorRunner(events);
        var account = Uuid.CreateVersion4();
        await events.AppendAsync(first, 0, [DomainEventSeed.Attach(new ValueChanged(500), account, 1)], ct);
        await using var v1 = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1));
        await using var v2 = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2));
        var initial = ProjectorDispatch<VersionedAccountProjector>.Create(new VersionedAccountProjector(v1), v1, v1.BoundIdentity);
        var replacement = ProjectorDispatch<VersionedAccountProjector>.Create(new VersionedAccountProjector(v2), v2, v2.BoundIdentity);
        await runner.RunAsync(initial, ProjectionCheckpoint.Start, ProjectionRunOptions.Default, ct);
        await events.AppendAsync(second, 0, [DomainEventSeed.Attach(new ValueChanged(625), account, 2)], ct);
        await client.Stream.DropAsync(first.ToString(), StreamCommitMode.Sync, ct);

        // Act
        var failure = await Record.ExceptionAsync(() =>
            runner.RunAsync(replacement, ProjectionCheckpoint.Start, ProjectionRunOptions.Default, ct)
                .AsTask());
        var read = await v2.ReadAsync(ct);

        // Assert
        Assert.IsType<InvalidEventCursorException>(failure);
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>(read.Error).Kind);
        Assert.Equal(500L, await ReadLegacyBalanceAsync(database, ct));
    }

    /// <summary>A replacement owner can resume while a stale owner loses both its batch and ability to claim again.</summary>
    [Fact]
    public async Task ShouldFencePreparedVersionGivenReplacementOwner()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        var pattern = EventStreamPattern.ForPattern("projection-fence-" + Uuid.CreateVersion4(), "accounts");
        var identity = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1);
        await using var stale = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1));
        await using var replacement = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1));
        var oldOwner = new ProjectionVersionOwner();
        var newOwner = new ProjectionVersionOwner();
        var start = ProjectionCheckpoint.Start;
        await ((IVersionedProjectionStore)stale).PrepareVersionAsync(identity, 1, oldOwner, events, ct);
        await using var pending = await stale.BeginAsync(new ProjectionBatchContext(identity, start), ct);
        await stale.SetAsync(pending.Writes!, 10, ct);
        await ((IVersionedProjectionStore)replacement).PrepareVersionAsync(identity, 1, newOwner, events, ct);

        // Act
        var rejected = await Record.ExceptionAsync(() => pending.CommitAsync(start, ct).AsTask());
        await pending.DisposeAsync();
        var lost = await Record.ExceptionAsync(() =>
            ((IVersionedProjectionStore)stale).PrepareVersionAsync(identity, 1, oldOwner, events, ct).AsTask());
        var staleActivation = await Record.ExceptionAsync(() =>
            ((IVersionedProjectionStore)stale).ActivateVersionAsync(start, true, ct).AsTask());
        await ((IVersionedProjectionStore)replacement).ActivateVersionAsync(start, true, ct);

        // Assert
        Assert.IsType<ProjectionConcurrencyException>(rejected);
        Assert.IsType<ProjectionConcurrencyException>(lost);
        Assert.IsType<ProjectionConcurrencyException>(staleActivation);
        Assert.Equal(start, await replacement.LoadCheckpointAsync(identity, ct));
        Assert.Equal(0L, (await replacement.ReadAsync(ct)).Value);
    }

    /// <summary>An already-active generation must still confirm its ownership after an idle pass.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ShouldRejectIdleActivationGivenReplacementClaim(long generation)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var events = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("idle-owner-changed", "accounts");
        var first = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1);
        var next = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, generation);
        await using var previous = new VersionedAccountRepository(database, first);
        await using var replacement = new VersionedAccountRepository(database, next);
        IVersionedProjectionStore oldVersion = previous;
        IVersionedProjectionStore newVersion = replacement;
        var checkpoint = ProjectionCheckpoint.Start;
        var oldOwner = new ProjectionVersionOwner();
        var newOwner = new ProjectionVersionOwner();
        await oldVersion.PrepareVersionAsync(first, 1, oldOwner, events, ct);
        await oldVersion.ActivateVersionAsync(checkpoint, true, ct);
        await newVersion.PrepareVersionAsync(next, generation, newOwner, events, ct);

        // Act
        var stale = await Record.ExceptionAsync(() => oldVersion.ActivateVersionAsync(checkpoint, true, ct).AsTask());
        await newVersion.ActivateVersionAsync(checkpoint, true, ct);

        // Assert
        Assert.True(newOwner.Fence > oldOwner.Fence);
        Assert.IsType<ProjectionConcurrencyException>(stale);
        Assert.Equal(0L, (await replacement.ReadAsync(ct)).Value);
    }

    /// <summary>A batch retains its original ownership fence even when its repository prepares for a new owner.</summary>
    [Fact]
    public async Task ShouldRejectStagedBatchGivenRepositoryOwnerChanges()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var events = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("batch-owner-changed", "accounts");
        var identity = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2);
        var start = ProjectionCheckpoint.Start;
        await using var store = new VersionedAccountRepository(database, identity);
        var versioned = (IVersionedProjectionStore)store;
        await versioned.PrepareVersionAsync(identity, 2, new ProjectionVersionOwner(), events, ct);
        await using var pending = await store.BeginAsync(new ProjectionBatchContext(identity, start), ct);
        await store.SetAsync(pending.Writes!, 10, ct);
        await versioned.PrepareVersionAsync(identity, 2, new ProjectionVersionOwner(), events, ct);
        await versioned.ActivateVersionAsync(start, true, ct);

        // Act
        var rejected = await Record.ExceptionAsync(() => pending.CommitAsync(start, ct).AsTask());
        await pending.DisposeAsync();

        // Assert
        Assert.IsType<ProjectionConcurrencyException>(rejected);
        Assert.Equal(start, await store.LoadCheckpointAsync(identity, ct));
        Assert.Equal(0L, (await store.ReadAsync(ct)).Value);
    }

    /// <summary>The reset fences writes from the old shape and rejects a different source using the same model tables.</summary>
    [Fact]
    public async Task ShouldFencePreviousWriterAndRejectAnotherSourceGivenRebuiltTables()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        var pattern = EventStreamPattern.ForPattern("projection-replace-" + Uuid.CreateVersion4(), "accounts");
        var otherPattern = EventStreamPattern.ForPattern(pattern.Realm, "other");
        var first = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1);
        var second = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2);
        var other = CheckpointIdentity.ForVersion("VersionedAccounts", otherPattern, 2);
        await using var v1 = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1));
        await using var v2 = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2));
        await using var intruder = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", otherPattern, 2));
        var start = ProjectionCheckpoint.Start;
        await ((IVersionedProjectionStore)v1).PrepareVersionAsync(first, 1, new ProjectionVersionOwner(), events, ct);
        await ((IVersionedProjectionStore)v1).ActivateVersionAsync(start, true, ct);
        await using var pending = await v1.BeginAsync(new ProjectionBatchContext(first, start), ct);
        await v1.SetAsync(pending.Writes!, 10, ct);

        // Act
        await ((IVersionedProjectionStore)v2).PrepareVersionAsync(second, 2, new ProjectionVersionOwner(), events, ct);
        var rejected = await Record.ExceptionAsync(() => pending.CommitAsync(start, ct).AsTask());
        await pending.DisposeAsync();
        await ((IVersionedProjectionStore)v2).ActivateVersionAsync(start, true, ct);
        var overlap = await Record.ExceptionAsync(() =>
            ((IVersionedProjectionStore)intruder).PrepareVersionAsync(other, 2, new ProjectionVersionOwner(), events, ct)
                .AsTask());

        // Assert
        Assert.IsType<ProjectionConcurrencyException>(rejected);
        Assert.Contains("owned by a different projector or source", Assert.IsType<InvalidOperationException>(overlap).Message);
        Assert.Equal(0L, (await v2.ReadAsync(ct)).Value);
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>((await v1.ReadAsync(ct)).Error).Kind);
    }

    /// <summary>A replacement hosted worker resumes preparation and activates the same requested version.</summary>
    [Fact]
    public async Task ShouldResumeOnWorkerRestartGivenInterruptedPreparation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")));
        var pattern = EventStreamPattern.ForPattern("projection-restart-" + Uuid.CreateVersion4(), "accounts");
        var stream = new EventStreamAddress(pattern.Realm, "accounts", "one");
        await events.AppendAsync(stream, 0,
            [DomainEventSeed.Attach(new ValueChanged(400), Uuid.CreateVersion4(), 1)], ct);
        await using var v1 = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 1));
        var initial = ProjectorDispatch<VersionedAccountProjector>.Create(new VersionedAccountProjector(v1), v1, v1.BoundIdentity);
        await new ProjectorRunner(events).RunAsync(initial, ProjectionCheckpoint.Start,
            ProjectionRunOptions.Default, ct);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var initialServices = CreateWorker(async token =>
        {
            preparing.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        using var recoveryServices = CreateWorker(null);
        var initialWorker = GetWorker(initialServices);
        var recoveryWorker = GetWorker(recoveryServices);
        await using var query = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2));

        // Act
        await initialWorker.StartAsync(ct);
        await preparing.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        var whilePreparing = await query.ReadAsync(ct);
        await initialWorker.StopAsync(ct);
        var rolledBack = await ReadLegacyBalanceAsync(database, ct);
        await recoveryWorker.StartAsync(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var resumed = await ReadWhenReadyAsync(deadline.Token);
        await recoveryWorker.StopAsync(ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>(whilePreparing.Error).Kind);
        Assert.Equal(400L, rolledBack);
        Assert.Equal(400L, resumed);
        var identity = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2);
        Assert.Equal(await events.GetTailCursorAsync(pattern, ct), (await query.LoadCheckpointAsync(identity, ct)).Cursor);

        ServiceProvider CreateWorker(Func<CancellationToken, ValueTask>? beforeSchema)
        {
            var services = new ServiceCollection();
            _ = services.AddSingleton<IDomainEventReader>(events);
            _ = services.AddScoped(_ => new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2), beforeSchema));
            _ = services.AddPortia()
                .AddTestProjector<VersionedAccountProjector, VersionedAccountRepository>(
                    new ProjectorIdentity("VersionedAccounts", pattern).ForVersion(2, ProjectionRebuildStrategy.InPlace))
                .AddWorkers().UseSingleProcessWorkloads();
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        static BackgroundService GetWorker(ServiceProvider provider) =>
            provider.GetServices<IHostedService>().OfType<BackgroundService>().Single();

        async ValueTask<long> ReadWhenReadyAsync(CancellationToken token)
        {
            while (true)
            {
                var result = await query.ReadAsync(token);

                if (result.IsSuccess)
                    return result.Value;

                await Task.Delay(TimeSpan.FromMilliseconds(25), token);
            }
        }
    }

    /// <summary>Recovery activates a committed candidate after losing the batch reply.</summary>
    [Fact]
    public async Task ShouldRecoverCommittedReplayGivenInterruptedActivation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")));
        var pattern = EventStreamPattern.ForPattern("projection-activation-" + Uuid.CreateVersion4(), "accounts");
        var stream = new EventStreamAddress(pattern.Realm, "accounts", "one");
        await events.AppendAsync(stream, 0,
            [DomainEventSeed.Attach(new ValueChanged(250), Uuid.CreateVersion4(), 1)], ct);
        var record = await events.ReadRecordAsync(stream, 0, ct);
        await using var initial = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2), loseBatchReply: true);
        var identity = CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2);
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(pattern, ct));
        var options = ProjectionRunOptions.Default;
        var runner = new ProjectorRunner(events);
        await using var recovered = new VersionedAccountRepository(database, CheckpointIdentity.ForVersion("VersionedAccounts", pattern, 2));
        var repeatedWrites = 0;
        var initialProjector = Bind(initial);
        var recoveredProjector = Bind(recovered, () => repeatedWrites++);

        // Act
        var lostReply = await Record.ExceptionAsync(() =>
            runner.RunAsync(initialProjector, ProjectionCheckpoint.Start, options, ct).AsTask());
        var before = await recovered.ReadAsync(ct);
        var proof = await ((IProjectionSourceStore)recovered).ReadCheckpointSourceAsync(new ProjectionBatchContext(identity, checkpoint), ct);
        var resumed = await runner.RunAsync(recoveredProjector, await recovered.LoadCheckpointAsync(identity, ct),
            options, ct);
        var after = await recovered.ReadAsync(ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(lostReply);
        Assert.True(failure.CommitOutcomeUnknown);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>(before.Error).Kind);
        Assert.Equal(checkpoint, resumed);
        Assert.NotNull(record);
        Assert.Equal(DomainEventPosition.FromRecord(record), proof);
        Assert.Equal(250L, after.Value);
        Assert.Equal(0, repeatedWrites);

        Projector Bind(VersionedAccountRepository store, Action? onWrite = null) =>
            ProjectorDispatch<VersionedAccountProjector>.Create(new VersionedAccountProjector(store, onWrite),
                store, identity);
    }

    /// <summary>The transaction that stages rows cannot publish them after losing its generation fence.</summary>
    [Theory]
    [InlineData(CassieProjectionWritePolicy.CassieDefault)]
    [InlineData(CassieProjectionWritePolicy.Replayable)]
    public async Task ShouldRejectStaleGenerationWriteGivenCommittedReplacement(CassieProjectionWritePolicy writePolicy)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var stale = await database.Source.OpenConnectionAsync(ct);
        await using var replacement = await database.Source.OpenConnectionAsync(ct);
        await ExecuteAsync(replacement, null,
            $"INSERT INTO {database.Checkpoints} (identity, cursor, revision) VALUES ('generation', 'v1', 1)");
        await using var transaction = await stale.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        if (writePolicy == CassieProjectionWritePolicy.Replayable)
            await ExecuteAsync(stale, transaction, "SET LOCAL cassie.projection_write_mode = 'replayable'");

        await ExecuteAsync(stale, transaction,
            $"INSERT INTO {database.Accounts} (identity, balance, label) VALUES ('stale', 5, '')");
        await ExecuteAsync(replacement, null,
            $"UPDATE {database.Checkpoints} SET revision = 2, cursor = 'v2' WHERE identity = 'generation' AND revision = 1");

        // Act
        var affected = await ExecuteAsync(stale, transaction,
            $"UPDATE {database.Checkpoints} SET revision = 2 WHERE identity = 'generation' AND revision = 1");
        await transaction.RollbackAsync(ct);

        // Assert
        Assert.Equal(0, affected);
        await using var rows = replacement.CreateCommand();
        rows.CommandText = $"SELECT balance FROM {database.Accounts} WHERE identity = 'stale'";
        Assert.Null(await rows.ExecuteScalarAsync(ct));

        async ValueTask<int> ExecuteAsync(CassieConnection connection, CassieTransaction? tx, string sql)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            return await command.ExecuteNonQueryAsync(ct);
        }
    }

    static async ValueTask<long> ReadLegacyBalanceAsync(Database database, CancellationToken ct)
    {
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT legacy_balance FROM {database.VersionedAccounts}";
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    sealed class RestoredSource(InMemoryEventStore original, InMemoryEventStore restored)
        : IDomainEventReader, IProjectionRebuildSource
    {
        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            restored.ReadAsync(stream, fromOffset, ct);

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct
        )
        {
            await foreach (var record in original.ReadAsync(pattern, cursor, ct))
            {
                var replacement = await restored.ReadRecordAsync(record.Stream, record.ResourceOffset, ct)
                                  ?? throw new InvalidOperationException("The restored source has a gap.");
                yield return replacement with { NextCursor = record.NextCursor };
            }
        }

        public int Compare(EventStreamPattern pattern, EventCursor left, EventCursor right) =>
            original.Compare(pattern, left, right);

        public ValueTask<EventCursor> CaptureRebuildTargetAsync(EventStreamPattern pattern, CancellationToken ct) =>
            original.GetTailCursorAsync(pattern, ct);

        public async ValueTask<DomainEventPosition?> ReadRebuildTargetAsync(
            EventStreamPattern pattern,
            EventCursor target,
            CancellationToken ct
        )
        {
            if (await ((IProjectionRebuildSource)original).ReadRebuildTargetAsync(pattern, target, ct) is not { } anchor)
                return null;

            var record = await restored.ReadRecordAsync(anchor.Stream, anchor.Offset, ct)
                         ?? throw new InvalidOperationException("The restored source has a gap.");
            return DomainEventPosition.FromRecord(record);
        }
    }

    internal sealed class VersionedAccountProjector(VersionedAccountRepository store, Action? onWrite = null)
        : IProjectorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            onWrite?.Invoke();
            await store.SetAsync(context.Batch, context.Trigger.Value, ct);
            return Result.Success;
        }
    }

    internal sealed class VersionedAccountRepository(
        Database database,
        ProjectorIdentity projector,
        Func<CancellationToken, ValueTask>? beforeSchema = null,
        bool loseBatchReply = false
    )
        : CassieProjectionStore(database.Persistence, projector, [database.VersionedAccounts],
            (schema, ct) => PrepareAsync(database, projector.ModelVersion!.Value, schema, beforeSchema, ct)), IProjectionStore
    {
        public VersionedAccountRepository(
            Database database,
            CheckpointIdentity identity,
            Func<CancellationToken, ValueTask>? beforeSchema = null,
            bool loseBatchReply = false
        )
            : this(database, new ProjectorIdentity(identity, ProjectionRebuildStrategy.InPlace), beforeSchema, loseBatchReply)
        {
        }

        internal CheckpointIdentity BoundIdentity => VersionedIdentity;
        string Table => database.VersionedAccounts;
        string BalanceColumn => ((IVersionedProjectionStore)this).ModelVersion == 1 ? "legacy_balance" : "balance";

        async ValueTask<IProjectionBatch> IProjectionStore.BeginAsync(ProjectionBatchContext context, CancellationToken ct)
        {
            var batch = await base.BeginAsync(context, ct);
            return loseBatchReply ? new LostReplyBatch(batch) : batch;
        }

        public async ValueTask SetAsync(ProjectionWriteBatch batch, long amount, CancellationToken ct)
        {
            await using var command = CreateCommand(batch,
                $"INSERT INTO {Table} (identity, {BalanceColumn}) VALUES (@identity, @balance) "
                + $"ON CONFLICT (identity) DO UPDATE SET {BalanceColumn} = EXCLUDED.{BalanceColumn}");
            _ = command.Parameters.Add(new Cntryl.Cassie.Commands.CassieParameter { ParameterName = "identity", Value = GetBatchProjectionKey(batch) });
            _ = command.Parameters.Add(new Cntryl.Cassie.Commands.CassieParameter { ParameterName = "balance", Value = amount });
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        public ValueTask<Result<long>> ReadAsync(
            CancellationToken ct,
            Func<CancellationToken, ValueTask>? beforeQuery = null
        ) => ReadVersionedAsync(async (read, token) =>
        {
            if (beforeQuery is not null)
                await beforeQuery(token);

            await using var command = read.CreateCommand(
                $"SELECT {BalanceColumn} FROM {Table} WHERE identity = @identity");
            _ = command.Parameters.Add(new Cntryl.Cassie.Commands.CassieParameter
            {
                ParameterName = "identity",
                Value = GetProjectionKey(read.VersionedIdentity!)
            });
            return (long?)await command.ExecuteScalarAsync(token) ?? 0;
        }, ct);

        static async ValueTask PrepareAsync(
            Database database,
            long version,
            CassieProjectionSchema schema,
            Func<CancellationToken, ValueTask>? beforeSchema,
            CancellationToken ct
        )
        {
            if (beforeSchema is not null)
                await beforeSchema(ct);

            var column = version == 1 ? "legacy_balance" : "balance";
            await using var command = schema.CreateCommand(
                $"CREATE TABLE {database.VersionedAccounts} (identity TEXT PRIMARY KEY, {column} BIGINT NOT NULL)");
            _ = await command.ExecuteNonQueryAsync(ct);
        }
    }

    sealed class LostReplyBatch(IProjectionBatch native) : IProjectionBatch, IProjectionCommitEvidence
    {
        public ProjectionWriteBatch? Writes => native.Writes;

        public ProjectionCommitOutcome CommitOutcome => ProjectionCommitOutcome.Unconfirmed;

        public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            await native.CommitAsync(checkpoint, ct);
            throw new IOException("The caller did not receive the projection commit acknowledgement.");
        }

        public ValueTask DisposeAsync() => native.DisposeAsync();
    }
}
