using System.Data;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>A new schema becomes queryable only after its own replay reaches the captured source end.</summary>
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
        await using var v1 = new VersionedAccountRepository(database, 1);
        await using var v2 = new VersionedAccountRepository(database, 2);
        var second = new ProjectionRunOptions { Version = 2, MaxEventsPerPass = 1 };
        var v1Projector = Bind(v1);
        var v2Projector = Bind(v2);
        var v1Progress = await runner.RunAsync(v1Projector, ProjectionCheckpoint.Start,
            new ProjectionRunOptions { Version = 1 }, ct);
        await using var admittedReader = (await v1.OpenReadyReadAsync(pattern, ct)).Value;
        var unrelated = Identity(stream.Realm);
        await using var unrelatedStore = new AccountRepository(database);
        var unrelatedCheckpoint = await runner.RunAsync(Adapt(unrelatedStore, unrelated), ProjectionCheckpoint.Start, ct: ct);

        // Act
        var firstPass = await runner.RunAsync(v2Projector, ProjectionCheckpoint.Start, second, ct);
        var whileReplaying = await v2.ReadAsync(pattern, ct);
        var previous = await v1.ReadAsync(pattern, ct);
        await events.AppendAsync(stream, 2, [DomainEventSeed.Attach(new ValueChanged(700), account, 3)], ct);
        var secondPass = await runner.RunAsync(v2Projector, firstPass, second, ct);
        var afterActivation = await v2.ReadAsync(pattern, ct);
        var superseded = await v1.ReadAsync(pattern, ct);
        var admittedBalance = await v1.ReadBalanceAsync(admittedReader, pattern, ct);
        var continued = await runner.RunAsync(v2Projector, secondPass, second, ct);
        await using var reopened = new VersionedAccountRepository(database, 2);
        var restarted = await runner.RunAsync(Bind(reopened), continued, second, ct);

        // Assert
        Assert.NotEqual(ProjectionCheckpoint.Start, firstPass);
        var replayError = Assert.IsType<RequestError>(whileReplaying.Error);
        Assert.Equal(RequestErrorKind.Unavailable, replayError.Kind);
        Assert.True(replayError.IsTransient);
        Assert.Equal(625L, previous.Value);
        Assert.Equal(625L, afterActivation.Value);
        Assert.Equal(625L, admittedBalance);
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>(superseded.Error).Kind);
        Assert.Equal(v1Progress, secondPass);
        Assert.NotEqual(secondPass, continued);
        Assert.Equal(continued, restarted);
        Assert.Equal(700L, (await reopened.ReadAsync(pattern, ct)).Value);
        Assert.Equal(unrelatedCheckpoint, await unrelatedStore.LoadCheckpointAsync(unrelated, ct));
        Assert.Equal(new AccountReadModel(account.ToString(), 1_125),
            await unrelatedStore.GetAsync(unrelated, account.ToString(), ct));

        Projector Bind(VersionedAccountRepository store) =>
            ProjectorDispatch<VersionedAccountProjector>.Create(new VersionedAccountProjector(store), store,
                "VersionedAccounts", pattern);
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
        var identity = new CheckpointIdentity("VersionedAccounts", pattern, CheckpointIdentity.VersionId(1));
        await using var stale = new VersionedAccountRepository(database, 1);
        await using var replacement = new VersionedAccountRepository(database, 1);
        var oldOwner = new ProjectionVersionOwner();
        var newOwner = new ProjectionVersionOwner();
        var start = ProjectionCheckpoint.Start;
        await ((IVersionedProjectionStore)stale).PrepareVersionAsync(identity, 1, oldOwner, events, ct);
        await using var pending = await stale.BeginAsync(new ProjectionBatchContext(identity, start), ct);
        await stale.SetAsync(10, ct);
        await ((IVersionedProjectionStore)replacement).PrepareVersionAsync(identity, 1, newOwner, events, ct);

        // Act
        var rejected = await Record.ExceptionAsync(() => pending.CommitAsync(start, ct).AsTask());
        await pending.DisposeAsync();
        var lost = await Record.ExceptionAsync(() =>
            ((IVersionedProjectionStore)stale).PrepareVersionAsync(identity, 1, oldOwner, events, ct).AsTask());
        await ((IVersionedProjectionStore)replacement).ActivateVersionAsync(start, true, ct);

        // Assert
        Assert.IsType<ProjectionConcurrencyException>(rejected);
        Assert.IsType<ProjectionConcurrencyException>(lost);
        Assert.Equal(start, await replacement.LoadCheckpointAsync(identity, ct));
        Assert.Equal(0L, (await replacement.ReadAsync(pattern, ct)).Value);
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
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var initialServices = CreateWorker(async token =>
        {
            preparing.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        using var recoveryServices = CreateWorker(null);
        var initialWorker = GetWorker(initialServices);
        var recoveryWorker = GetWorker(recoveryServices);
        await using var query = new VersionedAccountRepository(database, 2);

        // Act
        await initialWorker.StartAsync(ct);
        await preparing.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        var whilePreparing = await query.ReadAsync(pattern, ct);
        await initialWorker.StopAsync(ct);
        await recoveryWorker.StartAsync(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var resumed = await ReadWhenReadyAsync(deadline.Token);
        await recoveryWorker.StopAsync(ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>(whilePreparing.Error).Kind);
        Assert.Equal(400L, resumed);
        var identity = new CheckpointIdentity("VersionedAccounts", pattern, CheckpointIdentity.VersionId(2));
        Assert.Equal(await events.GetTailCursorAsync(pattern, ct), (await query.LoadCheckpointAsync(identity, ct)).Cursor);

        ServiceProvider CreateWorker(Func<CancellationToken, ValueTask>? beforeSchema)
        {
            var services = new ServiceCollection();
            _ = services.AddSingleton<IDomainEventReader>(events);
            _ = services.AddScoped(_ => new VersionedAccountRepository(database, 2, beforeSchema));
            _ = services.AddPortia()
                .AddProjector<VersionedAccountProjector, VersionedAccountRepository>("VersionedAccounts", pattern,
                    (store, _) => new VersionedAccountProjector(store),
                    options => options.Processing = new ProjectionRunOptions { Version = 2 })
                .AddWorkers().UseSingleProcessWorkloads();
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        static BackgroundService GetWorker(ServiceProvider provider) =>
            provider.GetServices<IHostedService>().OfType<BackgroundService>().Single();

        async ValueTask<long> ReadWhenReadyAsync(CancellationToken token)
        {
            while (true)
            {
                var result = await query.ReadAsync(pattern, token);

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
        await events.AppendAsync(new EventStreamAddress(pattern.Realm, "accounts", "one"), 0,
            [DomainEventSeed.Attach(new ValueChanged(250), Uuid.CreateVersion4(), 1)], ct);
        await using var initial = new VersionedAccountRepository(database, 2, loseBatchReply: true);
        var identity = new CheckpointIdentity("VersionedAccounts", pattern, CheckpointIdentity.VersionId(2));
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(pattern, ct));
        var options = new ProjectionRunOptions { Version = 2 };
        var runner = new ProjectorRunner(events);
        await using var recovered = new VersionedAccountRepository(database, 2);
        var repeatedWrites = 0;
        var initialProjector = Bind(initial);
        var recoveredProjector = Bind(recovered, () => repeatedWrites++);

        // Act
        var lostReply = await Record.ExceptionAsync(() =>
            runner.RunAsync(initialProjector, ProjectionCheckpoint.Start, options, ct).AsTask());
        var before = await recovered.ReadAsync(pattern, ct);
        var resumed = await runner.RunAsync(recoveredProjector, await recovered.LoadCheckpointAsync(identity, ct),
            options, ct);
        var after = await recovered.ReadAsync(pattern, ct);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(lostReply);
        Assert.True(failure.CommitOutcomeUnknown);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<RequestError>(before.Error).Kind);
        Assert.Equal(checkpoint, resumed);
        Assert.Equal(250L, after.Value);
        Assert.Equal(0, repeatedWrites);

        Projector Bind(VersionedAccountRepository store, Action? onWrite = null) =>
            ProjectorDispatch<VersionedAccountProjector>.Create(new VersionedAccountProjector(store, onWrite),
                store, identity.ComponentName, pattern);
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

    internal sealed class VersionedAccountProjector(VersionedAccountRepository store, Action? onWrite = null)
        : IProjectorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            onWrite?.Invoke();
            await store.SetAsync(context.Trigger.Value, ct);
            return Result.Success;
        }
    }

    internal sealed class VersionedAccountRepository(
        Database database,
        int version,
        Func<CancellationToken, ValueTask>? beforeSchema = null,
        bool loseBatchReply = false
    )
        : CassieProjectionRepository(database.Persistence, "VersionedAccounts", version,
            database.Accounts + "_v" + version,
            (connection, ct) => PrepareAsync(database, version, connection, beforeSchema, ct)), IProjectionStore
    {
        string Table => database.Accounts + "_v" + version;

        async ValueTask<IProjectionBatch> IProjectionStore.BeginAsync(ProjectionBatchContext context, CancellationToken ct)
        {
            var batch = await base.BeginAsync(context, ct);
            return loseBatchReply ? new LostReplyBatch(batch) : batch;
        }

        public async ValueTask SetAsync(long amount, CancellationToken ct)
        {
            await using var command = CreateCommand(
                $"INSERT INTO {Table} (identity, balance) VALUES (@identity, @balance) ON CONFLICT (identity) DO UPDATE SET balance = EXCLUDED.balance");
            _ = command.Parameters.Add(new Cntryl.Cassie.Commands.CassieParameter { ParameterName = "identity", Value = CurrentProjectionKey });
            _ = command.Parameters.Add(new Cntryl.Cassie.Commands.CassieParameter { ParameterName = "balance", Value = amount });
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        internal ValueTask<Result<CassieProjectionReadSession>> OpenReadyReadAsync(EventStreamPattern pattern, CancellationToken ct) =>
            OpenVersionedReadAsync(pattern, ct);

        public async ValueTask<Result<long>> ReadAsync(EventStreamPattern pattern, CancellationToken ct)
        {
            var result = await OpenReadyReadAsync(pattern, ct);

            if (!result.IsSuccess)
                return Result<long>.Failure(result.Error);

            await using var read = result.Value;
            return Result<long>.Success(await ReadBalanceAsync(read, pattern, ct));
        }

        internal async ValueTask<long> ReadBalanceAsync(
            CassieProjectionReadSession read,
            EventStreamPattern pattern,
            CancellationToken ct
        )
        {
            await using var command = read.CreateCommand(version == 1
                ? $"SELECT balance FROM {Table} WHERE identity = @identity"
                : $"SELECT balance + rewards FROM {Table} WHERE identity = @identity");
            _ = command.Parameters.Add(new Cntryl.Cassie.Commands.CassieParameter
            { ParameterName = "identity", Value = GetVersionedProjectionKey(pattern) });
            return (long?)await command.ExecuteScalarAsync(ct) ?? 0;
        }

        static async ValueTask PrepareAsync(
            Database database,
            int version,
            CassieConnection connection,
            Func<CancellationToken, ValueTask>? beforeSchema,
            CancellationToken ct
        )
        {
            if (beforeSchema is not null)
                await beforeSchema(ct);

            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE TABLE IF NOT EXISTS {database.Accounts}_v{version} "
                + (version == 1
                    ? "(identity TEXT PRIMARY KEY, balance BIGINT NOT NULL)"
                    : "(identity TEXT PRIMARY KEY, balance BIGINT NOT NULL, rewards BIGINT NOT NULL DEFAULT 0)");
            _ = await command.ExecuteNonQueryAsync(ct);
        }
    }

    sealed class LostReplyBatch(IProjectionBatch native) : IProjectionBatch, IProjectionCommitEvidence
    {
        public ProjectionCommitOutcome CommitOutcome => ProjectionCommitOutcome.Unconfirmed;

        public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            await native.CommitAsync(checkpoint, ct);
            throw new IOException("The caller did not receive the projection commit acknowledgement.");
        }

        public ValueTask DisposeAsync() => native.DisposeAsync();
    }
}
