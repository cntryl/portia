using System.Collections.Generic;
using Acme.Accounts.Common.Features.Accounts.Queries;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Acme.Accounts.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Acme.Accounts.Integration.Tests;

/// <summary>Qualifies the application-owned adapter through Portia's public projection contracts.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class PostgresProjectionTests
{
    static readonly TenantId Tenant = new("north");
    static readonly CheckpointIdentity Identity = new(AccountsPortiaExtensions.BalanceProjection.Name, EventStreamPattern.ForPattern(Tenant.Value, AccountsPortiaExtensions.StreamArea));
    static readonly ProjectorIdentity Versioned = AccountsPortiaExtensions.BalanceProjection.BindTenant(Tenant)
        .ForVersion(AccountsPortiaExtensions.BalanceVersion);

    /// <summary>An initial bounded replay can publish an empty projection.</summary>
    [Fact]
    public async Task ShouldPublishInitialGenerationGivenEmptySource()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(source, ct);
        var declaration = AccountsPortiaExtensions.BalanceProjection.ForVersion(1);
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.AddEventStreamSource<AccountOpened>(declaration.Checkpoint.Pattern)
                .AddEventStreamSource<TransactionPosted>(declaration.Checkpoint.Pattern)
                .AddEventStreamSource<BalanceSettled>(declaration.Checkpoint.Pattern)
                .AddAccountProjection(declaration);
            _ = builder.Services.AddScoped<IAccountProjectionRepository>(_ => new PostgresAccountRepository(source, declaration));
        });

        // Act
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([Tenant], ct).AsTask());

        // Assert
        Assert.Null(error);
        var identity = declaration.BindTenant(Tenant).Checkpoint;
        var repository = new PostgresAccountRepository(source, declaration);
        var published = (await repository.ReadAsync(identity, Uuid.CreateVersion4(), ct)).Value;
        Assert.Equal(identity, published.Identity);
        Assert.Equal(ProjectionCheckpoint.Start, published.Checkpoint);
        Assert.Null(published.Model);
    }

    /// <summary>An account lookup uses the model tables and its own history.</summary>
    [Fact]
    public async Task ShouldReadVerifiedSnapshotGivenReadRoleCanAccessOnlyAccountTables()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        var readerConnection = await database.CreateReadOnlyConnectionStringAsync(ct);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(source, ct);
        await using var revoke = source.CreateCommand("REVOKE SELECT ON account_ledger_checkpoint, account_ledger_source FROM accounts_reader");
        _ = await revoke.ExecuteNonQueryAsync(ct);
        var id = Uuid.CreateVersion4();
        var balance = new AccountReadModel(id, 250);
        var history = HistoryFor(id);
        var writer = new PostgresAccountRepository(source);
        await using (var batch = await writer.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct))
        {
            await writer.SaveAsync(batch.Writes!, balance, history, ct);
            await writer.StageCheckpointSourceAsync(batch.Writes!, history.Latest, ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("seen")), ct);
        }

        await using var readerSource = NpgsqlDataSource.Create(readerConnection);
        var reader = new PostgresAccountRepository(readerSource);

        // Act
        var read = await reader.ReadBalanceAsync(Identity, id, ct);

        // Assert
        Assert.Equal(new AccountProjectionEntry(balance, history), read.Value);
    }

    /// <summary>A captured balance requires its account history before it can inform an advisory decision.</summary>
    [Fact]
    public async Task ShouldReportUnavailableGivenSnapshotHasBalanceWithoutHistory()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var id = Uuid.CreateVersion4();
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(source, ct);
        await using var insert = source.CreateCommand("""
            INSERT INTO account_ledger_balance (pattern, generation, account_id, balance_cents)
            VALUES (@pattern, '', @account, 250)
            """);
        _ = insert.Parameters.AddWithValue("pattern", Identity.Pattern.ToString());
        _ = insert.Parameters.AddWithValue("account", id.ToGuid());
        _ = await insert.ExecuteNonQueryAsync(ct);
        var repository = new PostgresAccountRepository(source);

        // Act
        var result = await repository.ReadAsync(Identity, id, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind);
    }

    /// <summary>A failed checkpoint write rolls back the balance staged in that transaction.</summary>
    [Fact]
    public async Task ShouldRollBackBalanceGivenRejectedCheckpointUpdate()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(source, ct);
        await using (var reject = source.CreateCommand(
                         "ALTER TABLE account_ledger_checkpoint ADD CHECK (cursor <> 'reject')"))
        {
            _ = await reject.ExecuteNonQueryAsync(ct);
        }

        var id = Uuid.CreateVersion4();
        var other = Uuid.CreateVersion4();
        var repository = new PostgresAccountRepository(source);
        var batch = await repository.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct);
        Exception? error;

        await using (batch)
        {
            await repository.SaveBatchAsync(batch.Writes!, [
                new AccountProjectionEntry(new AccountReadModel(id, 500), HistoryFor(id)),
                new AccountProjectionEntry(new AccountReadModel(other, 250), HistoryFor(other))
            ], ct);
            await repository.StageCheckpointSourceAsync(batch.Writes!, SourceFor(id), ct);

            // Act
            error = await Record.ExceptionAsync(() => batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("reject")), ct).AsTask());
        }

        // Assert
        Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(error).SqlState);
        Assert.Equal(ProjectionCommitOutcome.NotCommitted, ((IProjectionCommitEvidence)batch).CommitOutcome);
        Assert.Equal(ProjectionCheckpoint.Start, await repository.LoadCheckpointAsync(Identity, ct));
        var snapshot = (await repository.ReadAsync(Identity, id, ct)).Value;
        Assert.Null(snapshot.Model);
        Assert.Null(snapshot.Source);
        Assert.Equal(new ProjectionSnapshot<AccountProjectionEntry?>(null, Identity, ProjectionCheckpoint.Start, null),
            (await repository.ReadAsync(Identity, other, ct)).Value);
    }

    /// <summary>The PostgreSQL adapter passes the same projection contract as Portia's built-in stores.</summary>
    [Fact]
    public async Task ShouldSatisfyProjectionConformanceGivenPostgresStore()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(source, ct);
        await using var reject = source.CreateCommand("ALTER TABLE account_ledger_checkpoint ADD CHECK (cursor <> 'reject')");
        _ = await reject.ExecuteNonQueryAsync(ct);
        var probe = new ProjectionProbe(source);

        // Act
        var error = await Record.ExceptionAsync(() => ProjectionStoreConformance.VerifyAsync(probe, ct).AsTask());

        // Assert
        Assert.Null(error);
    }

    /// <summary>After an unconfirmed response, replay reloads the checkpoint before applying another deposit.</summary>
    [Fact]
    public async Task ShouldApplyDepositOnceGivenCommitResponseLost()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(source, ct);
        var id = Uuid.CreateVersion4();
        var dropResponse = new ProjectionResponseLoss();
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddScoped<IAccountProjectionRepository>(provider => new UnconfirmedAccountProjection<PostgresAccountRepository>(
                provider.GetRequiredService<PostgresAccountRepository>(), dropResponse));
            _ = builder.AddAccountsFeature(Tenant, new ConfigurationBuilder().Build())
                .AddTransactionsFeature()
                .AddAccountsPostgresStorage(database.ConnectionString);
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, id), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new DepositFunds(Tenant, id, 500, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([Tenant], ct);
        var deposit = new DepositFunds(Tenant, id, 125, Uuid.CreateVersion4());
        Assert.True((await app.SendAsync(deposit, RequestActor.System, ct)).IsSuccess);
        dropResponse.Armed = true;

        // Act
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([Tenant], ct).AsTask());
        await app.RunUntilIdleAsync([Tenant], ct);

        // Assert
        var diagnostic = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Committing, diagnostic.Stage);
        Assert.True(diagnostic.CommitOutcomeUnknown);
        var account = await app.SendAsync(new GetAccount(Tenant, id), RequestActor.System, ct);
        Assert.Equal(new AccountReadModel(id, 625), account.Value);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var repository = app.Services.GetRequiredService<PostgresAccountRepository>();
        var snapshot = (await repository.ReadAsync(Versioned.Checkpoint, id, ct)).Value;
        Assert.Equal(await events.GetTailCursorAsync(Versioned.Checkpoint.Pattern, ct), snapshot.Checkpoint.Cursor);
        var settlement = await events.ReadRecordAsync(BalancePeriod.StreamFor(Tenant, id, 0), 2, ct);
        var posting = await events.ReadRecordAsync(Transaction.StreamFor(Tenant, deposit.RequestId), 1, ct);
        Assert.Equal(DomainEventPosition.FromRecord(settlement!), snapshot.Model?.History.Latest);
        Assert.Equal(DomainEventPosition.FromRecord(posting!), snapshot.Source);
    }

    /// <summary>The worker cannot advance a checkpoint whose source evidence is missing or different.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldKeepCheckpointGivenUnverifiedProjectionSource(bool hasEvidence)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var id = Uuid.CreateVersion4();
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(source, ct);
        await using var app = new ApplicationFixture(builder => builder
            .AddAccountsFeature(Tenant, new ConfigurationBuilder().Build())
            .AddTransactionsFeature()
            .AddAccountsPostgresStorage(database.ConnectionString));
        var opened = await app.SendAsync(new OpenAccount(Tenant, id), RequestActor.System, ct);
        Assert.True(opened.IsSuccess);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var identity = Versioned.Checkpoint;
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(identity.Pattern, ct));
        var wrongSource = SourceFor(id);
        var history = HistoryFor(id);
        var repository = new PostgresAccountRepository(source, Versioned);
        await ((IVersionedProjectionStore)repository).PrepareVersionAsync(identity, identity.Version!.Value,
            new ProjectionVersionOwner(), events, ct);
        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct))
        {
            await repository.SaveAsync(batch.Writes!, new AccountReadModel(id, 900), history, ct);

            if (hasEvidence)
                await repository.StageCheckpointSourceAsync(batch.Writes!, wrongSource, ct);

            await batch.CommitAsync(checkpoint, ct);
        }

        Assert.True((await app.SendAsync(new DepositFunds(Tenant, id, 125, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);

        // Act
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([Tenant], ct).AsTask());

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Contains("source record is missing or has changed", failure.InnerException?.Message, StringComparison.Ordinal);
        var snapshot = (await repository.ReadGenerationAsync(identity, id, ct)).Value;
        Assert.Equal(checkpoint, snapshot.Checkpoint);
        Assert.Equal(new AccountReadModel(id, 900), snapshot.Model?.Balance);
        Assert.Equal(hasEvidence ? wrongSource : null, snapshot.Source);
        Assert.Equal(history, snapshot.Model?.History);
    }

    /// <summary>A persisted cursor with an incompatible type cannot restart a live projection from its origin.</summary>
    [Fact]
    public async Task ShouldRejectProgressGivenIncompatibleCheckpointColumn()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(source, ct);
        var repository = new PostgresAccountRepository(source);
        var id = Uuid.CreateVersion4();

        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct))
        {
            await repository.SaveAsync(batch.Writes!, new AccountReadModel(id, 500), HistoryFor(id), ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("7")), ct);
        }

        await using var alter = source.CreateCommand("ALTER TABLE account_ledger_checkpoint ALTER COLUMN cursor TYPE bigint USING cursor::bigint");
        _ = await alter.ExecuteNonQueryAsync(ct);

        // Act
        var error = await Record.ExceptionAsync(() => repository.LoadCheckpointAsync(Identity, ct).AsTask());

        // Assert
        Assert.Contains("cursor", Assert.IsType<NotSupportedException>(error).Message, StringComparison.Ordinal);
        await using var balance = source.CreateCommand("SELECT balance_cents FROM account_ledger_balance");
        Assert.Equal(500m, await balance.ExecuteScalarAsync(ct));
    }

    static DomainEventPosition SourceFor(Uuid account) =>
        new(new EventStreamAddress(Tenant.Value, AccountsPortiaExtensions.StreamArea, account.ToString()), 0, Uuid.CreateVersion4());

    static AccountProjectionHistory HistoryFor(Uuid account)
    {
        var source = SourceFor(account);
        return new AccountProjectionHistory(source, source);
    }

    sealed class ProjectionProbe(NpgsqlDataSource source) : IProjectionStoreConformanceProbe
    {
        readonly Uuid _account = Uuid.CreateVersion4();
        readonly List<string> _labels = [];

        public CheckpointIdentity LiveIdentity => Identity;
        public CheckpointIdentity RebuildIdentity => new(Identity.ComponentName, Identity.Pattern, "rebuild");

        public async ValueTask ResetAsync(CancellationToken ct = default)
        {
            await using var command = source.CreateCommand(
                "TRUNCATE account_ledger_balance, account_ledger_history, account_ledger_checkpoint, account_ledger_source");
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        public ValueTask<IProjectionStoreConformanceSession> OpenSessionAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IProjectionStoreConformanceSession>(new ProbeSession(source, _account, _labels));

        sealed class ProbeSession(NpgsqlDataSource source, Uuid account, List<string> labels)
            : IProjectionStoreConformanceSession, IProjectionStore
        {
            readonly PostgresAccountRepository _repository = new(source);
            bool _rejectCheckpoint;

            public IProjectionStore Store => this;

            public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
                _repository.LoadCheckpointAsync(identity, ct);

            public async ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
                new ProbeBatch(await _repository.BeginAsync(context, ct), this);

            public ValueTask StageValueAsync(ProjectionWriteBatch batch, string value, CancellationToken ct = default)
            {
                labels.Add(value);
                return _repository.SaveAsync(batch, new AccountReadModel(account, labels.Count - 1), HistoryFor(account), ct);
            }

            public async ValueTask<string?> ReadValueAsync(CheckpointIdentity identity, CancellationToken ct = default)
            {
                await using var command = source.CreateCommand("""
                    SELECT balance_cents FROM account_ledger_balance
                    WHERE pattern = @pattern AND generation = @generation AND account_id = @account
                    """);
                _ = command.Parameters.AddWithValue("pattern", identity.Pattern.ToString());
                _ = command.Parameters.AddWithValue("generation", identity.RebuildId ?? "");
                _ = command.Parameters.AddWithValue("account", account.ToGuid());
                return await command.ExecuteScalarAsync(ct) is decimal index ? labels[checked((int)index)] : null;
            }

            public ValueTask FailNextCommitAsync(CancellationToken ct = default)
            {
                _rejectCheckpoint = true;
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            sealed class ProbeBatch(IProjectionBatch inner, ProbeSession session) : IProjectionBatch
            {
                public ProjectionWriteBatch? Writes => inner.Writes;

                public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
                {
                    if (session._rejectCheckpoint)
                    {
                        session._rejectCheckpoint = false;
                        checkpoint = new ProjectionCheckpoint(new EventCursor("reject"));
                    }

                    return inner.CommitAsync(checkpoint, ct);
                }

                public ValueTask DisposeAsync() => inner.DisposeAsync();
            }
        }
    }

}
