using System.Collections.Generic;

using Acme.Accounts.Tests.Support;
using Npgsql;

namespace Acme.Accounts.Integration.Tests;

/// <summary>Qualifies automatic side-by-side publication against a native PostgreSQL database.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class PostgresProjectionVersionTests
{
    static readonly ProjectorIdentity Projection = AccountsPortiaExtensions.BalanceProjection.BindTenant(new TenantId("north"));

    /// <summary>A reader admitted before publication survives retirement of the old generation's rows.</summary>
    [Fact]
    public async Task ShouldPinServingGenerationGivenConcurrentPublicationAndCleanup()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        var readerConnection = await database.CreateReadOnlyConnectionStringAsync(ct);
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        await using var readOnly = NpgsqlDataSource.Create(readerConnection);
        await PostgresAccountRepository.InitializeAsync(data, ct);
        var id = Uuid.CreateVersion4();
        var first = Projection.ForVersion(1);
        var next = Projection.ForVersion(1, generation: 2);
        var events = await SeedAsync(id, ct);
        var live = new PostgresAccountRepository(data, first);
        var candidate = new PostgresAccountRepository(data, next);
        var reader = new PostgresAccountRepository(readOnly, first);
        var checkpoint = await StageAsync(live, first.Checkpoint, events, id, 100, ct);
        await ((IVersionedProjectionStore)live).ActivateVersionAsync(checkpoint, true, ct);
        var ready = await StageAsync(candidate, next.Checkpoint, events, id, 200, ct);
        var before = (await reader.ReadAsync(first.Checkpoint, id, ct)).Value;
        var inspected = (await candidate.ReadGenerationAsync(next.Checkpoint, id, ct)).Value;
        await using var cleanupConnection = await data.OpenConnectionAsync(ct);
        await using var cleanup = await cleanupConnection.BeginTransactionAsync(ct);
        await using var retirement = new NpgsqlCommand("LOCK TABLE account_ledger_balance IN ACCESS EXCLUSIVE MODE", cleanupConnection, cleanup);
        _ = await retirement.ExecuteNonQueryAsync(ct);

        // Act
        var overlapping = reader.ReadAsync(first.Checkpoint, id, ct).AsTask();
        await WaitForLockAsync(data, """
            SELECT EXISTS (SELECT FROM pg_locks
                WHERE relation = 'account_ledger_balance'::regclass AND mode = 'AccessShareLock' AND NOT granted)
            """, ct);
        await ((IVersionedProjectionStore)candidate).ActivateVersionAsync(ready, true, ct);
        retirement.CommandText = "DELETE FROM account_ledger_balance WHERE pattern = @pattern AND generation = @generation";
        _ = retirement.Parameters.AddWithValue("pattern", first.Checkpoint.Pattern.ToString());
        _ = retirement.Parameters.AddWithValue("generation", first.Checkpoint.RebuildId!);
        _ = await retirement.ExecuteNonQueryAsync(ct);
        await cleanup.CommitAsync(ct);
        var pinned = (await overlapping).Value;
        var after = (await reader.ReadAsync(first.Checkpoint, id, ct)).Value;
        var stale = await Record.ExceptionAsync(async () =>
        {
            await using var batch = await live.BeginAsync(new ProjectionBatchContext(first.Checkpoint, checkpoint), ct);
        });

        // Assert
        Assert.Equal(first.Checkpoint, before.Identity);
        Assert.Equal(100m, before.Model?.Balance.BalanceCents);
        Assert.Equal(next.Checkpoint, inspected.Identity);
        Assert.Equal(200m, inspected.Model?.Balance.BalanceCents);
        Assert.Equal(before, pinned);
        Assert.Equal(inspected, after);
        Assert.IsType<ProjectionConcurrencyException>(stale);
    }

    /// <summary>A durable successor fences the original owner, even if the original preparation rolled back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRecoverInitialClaimGivenCommitRollback(bool successorClaims)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(data, ct);
        await using var reject = data.CreateCommand("""
            CREATE FUNCTION fail_projection_claim() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'Injected projection claim rollback';
            END;
            $$;
            CREATE CONSTRAINT TRIGGER fail_projection_claim AFTER INSERT ON account_ledger_projection_generation
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION fail_projection_claim();
            """);
        _ = await reject.ExecuteNonQueryAsync(ct);
        var declaration = Projection.ForVersion(1);
        var source = new InMemoryEventStore();
        var oldOwner = new ProjectionVersionOwner();
        var successor = new ProjectionVersionOwner();
        IVersionedProjectionStore previous = new PostgresAccountRepository(data, declaration);
        IVersionedProjectionStore replacement = new PostgresAccountRepository(data, declaration);

        // Act
        var interrupted = await Record.ExceptionAsync(() =>
            previous.PrepareVersionAsync(declaration.Checkpoint, 1, oldOwner, source, ct).AsTask());
        await using var count = data.CreateCommand("SELECT count(*) FROM account_ledger_projection_generation");
        var generationCount = (long)(await count.ExecuteScalarAsync(ct))!;
        await using var remove = data.CreateCommand("DROP TRIGGER fail_projection_claim ON account_ledger_projection_generation");
        _ = await remove.ExecuteNonQueryAsync(ct);

        if (successorClaims)
            await replacement.PrepareVersionAsync(declaration.Checkpoint, 1, successor, source, ct);

        var retry = await Record.ExceptionAsync(() =>
            previous.PrepareVersionAsync(declaration.Checkpoint, 1, oldOwner, source, ct).AsTask());
        await using var selectOwner = data.CreateCommand("SELECT owner FROM account_ledger_projection_generation");
        var durableOwner = await selectOwner.ExecuteScalarAsync(ct);

        // Assert
        Assert.Contains("Injected projection claim rollback", Assert.IsType<PostgresException>(interrupted).Message, StringComparison.Ordinal);
        Assert.Equal(0L, generationCount);
        Assert.Equal(1L, oldOwner.Fence);

        if (successorClaims)
            Assert.IsType<ProjectionConcurrencyException>(retry);
        else
            Assert.Null(retry);

        Assert.Equal(successorClaims ? successor.Id : oldOwner.Id, durableOwner);
    }

    /// <summary>A takeover or superseding build revokes both native writes and publication.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ShouldRejectStaleOwnerGivenReplacementClaim(long generation)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(data, ct);
        var first = Projection.ForVersion(1);
        var next = Projection.ForVersion(1, generation: generation);
        var old = new PostgresAccountRepository(data, first);
        var replacement = new PostgresAccountRepository(data, next);
        var oldVersion = (IVersionedProjectionStore)old;
        var newVersion = (IVersionedProjectionStore)replacement;
        var events = new InMemoryEventStore();
        var previousOwner = new ProjectionVersionOwner();
        var checkpoint = ProjectionCheckpoint.Start;
        await oldVersion.PrepareVersionAsync(first.Checkpoint, 1, previousOwner, events, ct);

        // Act
        await newVersion.PrepareVersionAsync(next.Checkpoint, generation, new ProjectionVersionOwner(), events, ct);
        var write = await Record.ExceptionAsync(async () =>
        {
            await using var batch = await old.BeginAsync(new ProjectionBatchContext(first.Checkpoint, checkpoint), ct);
        });
        var activate = await Record.ExceptionAsync(() => oldVersion.ActivateVersionAsync(checkpoint, true, ct).AsTask());
        var reclaim = await Record.ExceptionAsync(() => oldVersion.PrepareVersionAsync(first.Checkpoint, 1, previousOwner, events, ct).AsTask());
        await newVersion.ActivateVersionAsync(checkpoint, true, ct);

        // Assert
        Assert.IsType<ProjectionConcurrencyException>(write);
        Assert.IsType<ProjectionConcurrencyException>(activate);
        Assert.IsType<ProjectionConcurrencyException>(reclaim);
        Assert.Equal(next.Checkpoint, (await replacement.ReadAsync(next.Checkpoint, Uuid.CreateVersion4(), ct)).Value.Identity);
    }

    /// <summary>A takeover waits until the transaction holding the previous fence releases its row.</summary>
    [Fact]
    public async Task ShouldSerializeTakeoverGivenAnOpenProjectionBatch()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        var successorSettings = new NpgsqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = "accounts-generation-takeover" };
        await using var successorData = NpgsqlDataSource.Create(successorSettings.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(data, ct);
        var id = Uuid.CreateVersion4();
        var declaration = Projection.ForVersion(1);
        var identity = declaration.Checkpoint;
        var old = new PostgresAccountRepository(data, declaration);
        var successor = new PostgresAccountRepository(successorData, declaration);
        var events = await SeedAsync(id, ct);
        await ((IVersionedProjectionStore)old).PrepareVersionAsync(identity, 1, new ProjectionVersionOwner(), events, ct);
        var evidence = DomainEventPosition.FromRecord((await events.ReadRecordAsync(AccountStream(id), 0, ct))!);
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(identity.Pattern, ct));
        await using var pending = await old.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        await old.SaveAsync(pending.Writes!, new AccountReadModel(id, 100), new AccountProjectionHistory(evidence, evidence), ct);
        await old.StageCheckpointSourceAsync(pending.Writes!, evidence, ct);

        // Act
        var claim = ((IVersionedProjectionStore)successor).PrepareVersionAsync(
            identity, 1, new ProjectionVersionOwner(), events, ct).AsTask();
        await WaitForLockAsync(data, """
            SELECT EXISTS (SELECT FROM pg_stat_activity
                WHERE application_name = 'accounts-generation-takeover' AND wait_event_type = 'Lock')
            """, ct);
        var claimedBeforeCommit = claim.IsCompleted;
        await pending.CommitAsync(checkpoint, ct);
        await pending.DisposeAsync();
        await claim;
        var stale = await Record.ExceptionAsync(async () =>
        {
            await using var batch = await old.BeginAsync(new ProjectionBatchContext(identity, checkpoint), ct);
        });
        await ((IVersionedProjectionStore)successor).ActivateVersionAsync(checkpoint, true, ct);
        var serving = (await successor.ReadAsync(identity, id, ct)).Value;

        // Assert
        Assert.False(claimedBeforeCommit);
        Assert.IsType<ProjectionConcurrencyException>(stale);
        Assert.Equal(checkpoint, serving.Checkpoint);
        Assert.Equal(100m, serving.Model?.Balance.BalanceCents);
    }

    /// <summary>Reusing the same owner recognizes publication even when its retry still holds preparation state.</summary>
    [Fact]
    public async Task ShouldRecognizeCommittedPublicationGivenUnconfirmedLocalResult()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(data, ct);
        var declaration = Projection.ForVersion(1);
        var first = (IVersionedProjectionStore)new PostgresAccountRepository(data, declaration);
        var retryRepository = new PostgresAccountRepository(data, declaration);
        var retry = (IVersionedProjectionStore)retryRepository;
        var events = new InMemoryEventStore();
        var owner = new ProjectionVersionOwner();
        var checkpoint = ProjectionCheckpoint.Start;
        await first.PrepareVersionAsync(declaration.Checkpoint, 1, owner, events, ct);
        await retry.PrepareVersionAsync(declaration.Checkpoint, 1, owner, events, ct);
        await first.ActivateVersionAsync(checkpoint, true, ct);

        // Act
        await retry.ActivateVersionAsync(checkpoint, true, ct);

        // Assert
        Assert.Equal(declaration.Checkpoint, (await retryRepository.ReadAsync(declaration.Checkpoint, Uuid.CreateVersion4(), ct)).Value.Identity);
    }

    /// <summary>Rollback publishes a fresh build of the earlier model shape.</summary>
    [Fact]
    public async Task ShouldReopenCompatibleReadsGivenRollbackUnderNewGeneration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(data, ct);
        var id = Uuid.CreateVersion4();
        var first = Projection.ForVersion(1);
        var next = Projection.ForVersion(2);
        var rollback = Projection.ForVersion(1, generation: 3);
        var old = new PostgresAccountRepository(data, first);
        var current = new PostgresAccountRepository(data, next);
        var candidate = new PostgresAccountRepository(data, rollback);
        var events = await SeedAsync(id, ct);
        var checkpoint = await StageAsync(old, first.Checkpoint, events, id, 100, ct);
        await ((IVersionedProjectionStore)old).ActivateVersionAsync(checkpoint, true, ct);
        checkpoint = await StageAsync(current, next.Checkpoint, events, id, 200, ct);
        await ((IVersionedProjectionStore)current).ActivateVersionAsync(checkpoint, true, ct);
        var before = await old.ReadAsync(first.Checkpoint, id, ct);
        checkpoint = await StageAsync(candidate, rollback.Checkpoint, events, id, 300, ct);

        // Act
        await ((IVersionedProjectionStore)candidate).ActivateVersionAsync(checkpoint, true, ct);
        var after = await old.ReadAsync(first.Checkpoint, id, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, before.Error?.Kind);
        Assert.Equal(rollback.Checkpoint, after.Value.Identity);
        Assert.Equal(300m, after.Value.Model?.Balance.BalanceCents);
    }

    /// <summary>A restored source with missing or replaced history cannot authorize publication.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldPreserveServingModelGivenInvalidRestoredSource(bool missing)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(data, ct);
        var id = Uuid.CreateVersion4();
        var first = Projection.ForVersion(1);
        var next = Projection.ForVersion(1, generation: 2);
        var serving = new PostgresAccountRepository(data, first);
        var candidate = new PostgresAccountRepository(data, next);
        var events = await SeedAsync(id, ct);
        var checkpoint = await StageAsync(serving, first.Checkpoint, events, id, 100, ct);
        await ((IVersionedProjectionStore)serving).ActivateVersionAsync(checkpoint, true, ct);
        var restored = new RestoredSource(events, missing);

        // Act
        var failure = await Record.ExceptionAsync(() => ((IVersionedProjectionStore)candidate)
            .PrepareVersionAsync(next.Checkpoint, 2, new ProjectionVersionOwner(), restored, ct).AsTask());
        var snapshot = (await serving.ReadAsync(first.Checkpoint, id, ct)).Value;

        // Assert
        if (missing)
            Assert.IsType<InvalidEventCursorException>(failure);
        else
            Assert.Contains("retained replay source", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);

        Assert.Equal(first.Checkpoint, snapshot.Identity);
        Assert.Equal(100m, snapshot.Model?.Balance.BalanceCents);
    }

    /// <summary>Publication checks the serving checkpoint even when the candidate captured an empty target.</summary>
    [Fact]
    public async Task ShouldRejectActivationGivenPredecessorProgressWasReplacedAfterPreparation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(data, ct);
        var id = Uuid.CreateVersion4();
        var first = Projection.ForVersion(1);
        var next = Projection.ForVersion(1, generation: 2);
        var serving = new PostgresAccountRepository(data, first);
        var candidate = new PostgresAccountRepository(data, next);
        var events = new InMemoryEventStore();
        var original = (IVersionedProjectionStore)serving;
        var pending = (IVersionedProjectionStore)candidate;
        var empty = ProjectionCheckpoint.Start;
        await original.PrepareVersionAsync(first.Checkpoint, 1, new ProjectionVersionOwner(), events, ct);
        await original.ActivateVersionAsync(empty, true, ct);
        var source = new RestoredSource(events, missing: false, restored: false);
        await pending.PrepareVersionAsync(next.Checkpoint, 2, new ProjectionVersionOwner(), source, ct);
        await AppendOpeningAsync(events, id, ct);
        var evidence = DomainEventPosition.FromRecord((await events.ReadRecordAsync(AccountStream(id), 0, ct))!);
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(first.Checkpoint.Pattern, ct));
        await CommitBalanceAsync(serving, first.Checkpoint, id, 100, evidence, checkpoint, ct);
        source.Restore();

        // Act
        var failure = await Record.ExceptionAsync(() => pending.ActivateVersionAsync(empty, true, ct).AsTask());

        // Assert
        Assert.Contains("retained replay source", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
        var snapshot = (await serving.ReadAsync(first.Checkpoint, id, ct)).Value;
        Assert.Equal(first.Checkpoint, snapshot.Identity);
        Assert.Equal(checkpoint, snapshot.Checkpoint);
        Assert.Equal(100m, snapshot.Model?.Balance.BalanceCents);
    }

    static async Task WaitForLockAsync(NpgsqlDataSource data, string sql, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await using var waiting = data.CreateCommand(sql);

        while (!Equals(await waiting.ExecuteScalarAsync(timeout.Token), true))
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
    }

    static async ValueTask<InMemoryEventStore> SeedAsync(Uuid id, CancellationToken ct)
    {
        var events = new InMemoryEventStore();
        await AppendOpeningAsync(events, id, ct);
        return events;
    }

    static async ValueTask AppendOpeningAsync(InMemoryEventStore events, Uuid id, CancellationToken ct) =>
        await events.AppendAsync(AccountStream(id), 0,
            [DomainEventSeed.Attach(new AccountOpened(new ActorAttribution("operator", "test")), id, 1)], ct);

    static async ValueTask<ProjectionCheckpoint> StageAsync(
        PostgresAccountRepository repository,
        CheckpointIdentity identity,
        InMemoryEventStore events,
        Uuid id,
        decimal balance,
        CancellationToken ct
    )
    {
        await ((IVersionedProjectionStore)repository).PrepareVersionAsync(identity, identity.Version!.Value,
            new ProjectionVersionOwner(), events, ct);
        var record = (await events.ReadRecordAsync(AccountStream(id), 0, ct))!;
        var evidence = DomainEventPosition.FromRecord(record);
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(identity.Pattern, ct));
        await CommitBalanceAsync(repository, identity, id, balance, evidence, checkpoint, ct);
        return checkpoint;
    }

    static async ValueTask CommitBalanceAsync(
        PostgresAccountRepository repository,
        CheckpointIdentity identity,
        Uuid id,
        decimal balance,
        DomainEventPosition evidence,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        await using var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);
        await repository.SaveAsync(batch.Writes!, new AccountReadModel(id, balance), new AccountProjectionHistory(evidence, evidence), ct);
        await repository.StageCheckpointSourceAsync(batch.Writes!, evidence, ct);
        await batch.CommitAsync(checkpoint, ct);
    }

    static EventStreamAddress AccountStream(Uuid id) => new(Projection.Checkpoint.Pattern.Realm, AccountsPortiaExtensions.StreamArea, id.ToString());

    sealed class RestoredSource(InMemoryEventStore original, bool missing, bool restored = true) : IProjectionRebuildSource, IDomainEventReader
    {
        readonly IProjectionRebuildSource _original = original;
        bool _restored = restored;

        internal void Restore() => _restored = true;

        public int Compare(EventStreamPattern pattern, EventCursor left, EventCursor right) => _original.Compare(pattern, left, right);

        public ValueTask<EventCursor> CaptureRebuildTargetAsync(EventStreamPattern pattern, CancellationToken ct) =>
            _original.CaptureRebuildTargetAsync(pattern, ct);

        public async ValueTask<DomainEventPosition?> ReadRebuildTargetAsync(EventStreamPattern pattern, EventCursor target, CancellationToken ct)
        {
            var evidence = await _original.ReadRebuildTargetAsync(pattern, target, ct);

            if (!_restored || evidence is null)
                return evidence;

            if (missing)
                throw new InvalidEventCursorException();

            return evidence with { EventId = Uuid.CreateVersion4() };
        }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            original.ReadAsync(stream, fromOffset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            original.ReadAsync(pattern, cursor, ct);

        public async ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct)
        {
            var record = await original.ReadRecordAsync(stream, offset, ct);

            if (!_restored || record is null)
                return record;

            if (missing)
                return null;

            var replacement = record.Event with { };
            replacement.AttachMetadata(record.Event.Metadata with { EventId = Uuid.CreateVersion4() });
            return record with { Event = replacement };
        }
    }
}
