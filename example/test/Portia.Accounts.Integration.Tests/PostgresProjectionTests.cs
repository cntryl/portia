using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portia.Accounts.Tests.Support;

namespace Portia.Accounts.Integration.Tests;

/// <summary>Qualifies the application-owned adapter through Portia's public projection contracts.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class PostgresProjectionTests
{
    static readonly TenantId Tenant = new("north");
    static readonly CheckpointIdentity Identity = new(AccountFeature.ProjectorName, EventStreamPattern.ForPattern(Tenant.Value, "accounts"));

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
                         "ALTER TABLE accounts_balance_checkpoint ADD CHECK (cursor <> 'reject')"))
        {
            _ = await reject.ExecuteNonQueryAsync(ct);
        }

        var id = Uuid.CreateVersion4();
        var repository = new PostgresAccountRepository(source);

        // Act
        Exception? error;
        ProjectionCommitOutcome outcome;

        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct))
        {
            await repository.SaveAsync(new AccountReadModel(id, 500), SourceFor(id), ct);
            error = await Record.ExceptionAsync(() => batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("reject")), ct).AsTask());
            outcome = ((IProjectionCommitEvidence)batch).CommitOutcome;
        }

        // Assert
        Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(error).SqlState);
        Assert.Equal(ProjectionCommitOutcome.NotCommitted, outcome);
        Assert.Equal(ProjectionCheckpoint.Start, await repository.LoadCheckpointAsync(Identity, ct));
        var snapshot = (await repository.ReadAsync(Identity, id, ct)).Value;
        Assert.Null(snapshot.Balance);
        Assert.Null(snapshot.Source);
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
        await using var reject = source.CreateCommand("ALTER TABLE accounts_balance_checkpoint ADD CHECK (cursor <> 'reject')");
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
        var dropResponse = new DropResponse();
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.AddAccountsFeature(Tenant, new ConfigurationBuilder().Build())
                .AddAccountsPostgresStorage(database.ConnectionString, projectBalances: false)
                .AddAccountProjection<UnreliableStore>();
            _ = builder.Services.AddScoped(provider => new UnreliableStore(provider.GetRequiredService<PostgresAccountRepository>(), dropResponse));
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, id, 500), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([Tenant], ct);
        Assert.True((await app.SendAsync(new DepositFunds(Tenant, id, 125, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);
        dropResponse.Armed = true;

        // Act
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([Tenant], ct).AsTask());
        await app.RunUntilIdleAsync([Tenant], ct);
        var account = await app.SendAsync(new GetAccount(Tenant, id), RequestActor.System, ct);

        // Assert
        var diagnostic = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Committing, diagnostic.Stage);
        Assert.True(diagnostic.CommitOutcomeUnknown);
        Assert.Equal(new AccountReadModel(id, 625), account.Value);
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
            .AddAccountsPostgresStorage(database.ConnectionString));
        var opened = await app.SendAsync(new OpenAccount(Tenant, id, 500), RequestActor.System, ct);
        Assert.True(opened.IsSuccess);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(Identity.Pattern, ct));
        var wrongHistory = SourceFor(id);
        var repository = new PostgresAccountRepository(source);
        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(Identity, ProjectionCheckpoint.Start), ct))
        {
            await repository.SaveAsync(new AccountReadModel(id, 900), wrongHistory, ct);
            await batch.CommitAsync(checkpoint, ct);
        }

        if (!hasEvidence)
        {
            await using var remove = source.CreateCommand("DELETE FROM accounts_balance_source");
            _ = await remove.ExecuteNonQueryAsync(ct);
        }

        Assert.True((await app.SendAsync(new DepositFunds(Tenant, id, 125, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);

        // Act
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([Tenant], ct).AsTask());

        // Assert
        Assert.Equal(ProcessorFailureStage.Handling, Assert.IsType<ProcessorFailureException>(error).Stage);
        var snapshot = (await repository.ReadAsync(Identity, id, ct)).Value;
        Assert.Equal(checkpoint, snapshot.Checkpoint);
        Assert.Equal(new AccountReadModel(id, 900), snapshot.Balance);
        Assert.Equal(hasEvidence ? wrongHistory : null, snapshot.Source);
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
            await repository.SaveAsync(new AccountReadModel(id, 500), SourceFor(id), ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("7")), ct);
        }

        await using var alter = source.CreateCommand("ALTER TABLE accounts_balance_checkpoint ALTER COLUMN cursor TYPE bigint USING cursor::bigint");
        _ = await alter.ExecuteNonQueryAsync(ct);

        // Act
        var error = await Record.ExceptionAsync(() => repository.LoadCheckpointAsync(Identity, ct).AsTask());

        // Assert
        Assert.Contains("cursor", Assert.IsType<NotSupportedException>(error).Message, StringComparison.Ordinal);
        await using var balance = source.CreateCommand("SELECT balance_cents FROM accounts_balance");
        Assert.Equal(500L, await balance.ExecuteScalarAsync(ct));
    }

    static AccountProjectionSource SourceFor(Uuid account) =>
        new(new EventStreamAddress(Tenant.Value, AccountFeature.StreamArea, account.ToString()), 0, Uuid.CreateVersion4());

    sealed class ProjectionProbe(NpgsqlDataSource source) : IProjectionStoreConformanceProbe
    {
        readonly Uuid _account = Uuid.CreateVersion4();
        readonly List<string> _labels = [];

        public CheckpointIdentity LiveIdentity => Identity;
        public CheckpointIdentity RebuildIdentity => new(Identity.ComponentName, Identity.Pattern, "rebuild");

        public async ValueTask ResetAsync(CancellationToken ct = default)
        {
            await using var command = source.CreateCommand("TRUNCATE accounts_balance, accounts_balance_checkpoint, accounts_balance_source");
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

            public ValueTask StageValueAsync(string value, CancellationToken ct = default)
            {
                labels.Add(value);
                return _repository.SaveAsync(new AccountReadModel(account, labels.Count - 1), SourceFor(account), ct);
            }

            public async ValueTask<string?> ReadValueAsync(CheckpointIdentity identity, CancellationToken ct = default)
            {
                await using var command = source.CreateCommand("""
                    SELECT balance_cents FROM accounts_balance
                    WHERE pattern = @pattern AND generation = @generation AND account_id = @account
                    """);
                _ = command.Parameters.AddWithValue("pattern", identity.Pattern.ToString());
                _ = command.Parameters.AddWithValue("generation", identity.RebuildId ?? "");
                _ = command.Parameters.AddWithValue("account", account.ToGuid());
                return await command.ExecuteScalarAsync(ct) is long index ? labels[checked((int)index)] : null;
            }

            public ValueTask FailNextCommitAsync(CancellationToken ct = default)
            {
                _rejectCheckpoint = true;
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            sealed class ProbeBatch(IProjectionBatch inner, ProbeSession session) : IProjectionBatch
            {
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

    sealed class DropResponse
    {
        public bool Armed { get; set; }
    }

    sealed class UnreliableStore(PostgresAccountRepository inner, DropResponse drop)
        : IProjectionStore, IAccountProjectionRepository
    {
        public ValueTask<AccountReadModel?> GetForUpdateAsync(Uuid accountId, CancellationToken ct) =>
            inner.GetForUpdateAsync(accountId, ct);

        public ValueTask<(ProjectionCheckpoint Checkpoint, AccountProjectionSource? Source)> GetProgressAsync(

            CheckpointIdentity identity,

            CancellationToken ct

        ) => inner.GetProgressAsync(identity, ct);

        public ValueTask SaveAsync(AccountReadModel account, AccountProjectionSource source, CancellationToken ct) =>
            inner.SaveAsync(account, source, ct);

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            inner.LoadCheckpointAsync(identity, ct);

        public async ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
            new UnreliableBatch(await inner.BeginAsync(context, ct), drop);
    }

    sealed class UnreliableBatch(IProjectionBatch inner, DropResponse drop) : IProjectionBatch, IProjectionCommitEvidence
    {
        public ProjectionCommitOutcome CommitOutcome { get; private set; }

        public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            await inner.CommitAsync(checkpoint, ct);
            CommitOutcome = ProjectionCommitOutcome.Committed;

            if (drop.Armed)
            {
                drop.Armed = false;
                CommitOutcome = ProjectionCommitOutcome.Unconfirmed;
                throw new InvalidOperationException("The acknowledgement was lost.");
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
