using System.Collections.Generic;
using System.Text.Json;
using Acme.Accounts.Common.Features.Accounts.Queries;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Accounts.Aggregates;
using Acme.Accounts.Core.Features.Accounts.Projectors;
using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Cntryl.Fitz;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyFixture(typeof(FitzTestFixture))]

namespace Acme.Accounts.Integration.Tests;

/// <summary>Exercises application-owned account storage with real Fitz.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountRepositoryTests(FitzTestFixture fitz)
{
    /// <summary>The request bus can use a replacement reader while the Fitz writer commits the ledger.</summary>
    [Fact]
    public async Task ShouldKeepFitzWriterGivenReplacementReadAdapter()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("north");
        var accountId = Uuid.CreateVersion4();
        var configuration = new ConfigurationBuilder().Build();
        var identity = new CheckpointIdentity(AccountsPortiaExtensions.BalanceProjection.Name,
            EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea));
        await using var app = await fitz.CreateApplicationAsync(builder =>
        {
            _ = builder.Services.AddScoped<IAccountProjectionView, ReplacementReadAdapter>();
            _ = builder.Services.AddSingleton<IDomainEventReader>(scope =>
                new ObservedEventReader(scope.GetRequiredService<IEventStore>()));
            _ = builder.AddAccountsFeature(tenant, configuration).AddTransactionsFeature().AddAccountsFitzStorage(configuration);
        }, ct);

        // Act
        var opening = await app.SendAsync(new OpenAccount(tenant, accountId), RequestActor.System, ct);
        var deposit = await app.SendAsync(new DepositFunds(tenant, accountId, 125, Uuid.CreateVersion4()), RequestActor.System, ct);
        var committed = await app.RunProcessorUntilIdleAsync<AccountProjector>(tenant, ct);
        var result = await app.SendAsync(new GetAccount(tenant, accountId), RequestActor.System, ct);

        // Assert
        Assert.True(opening.IsSuccess);
        Assert.True(deposit.IsSuccess);
        Assert.Equal(new AccountReadModel(accountId, 900), result.Value);
        var writer = Assert.IsType<FitzAccountRepository>(app.Services.GetRequiredService<IAccountProjectionRepository>());
        var snapshot = (await writer.ReadAsync(identity, accountId, ct)).Value;
        Assert.Equal(new AccountReadModel(accountId, 125), snapshot.Model?.Balance);
        Assert.Equal(committed, snapshot.Checkpoint);
        var reader = Assert.IsType<ObservedEventReader>(app.Services.GetRequiredService<IDomainEventReader>());
        Assert.True(reader.PatternReads > 0);
        Assert.Equal(await reader.GetTailCursorAsync(identity.Pattern, ct), snapshot.Checkpoint.Cursor);
    }

    sealed class ObservedEventReader(IDomainEventReader source) : IDomainEventReader
    {
        public int PatternReads { get; private set; }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            source.ReadAsync(stream, fromOffset, ct);

        public ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct) =>
            source.ReadRecordAsync(stream, offset, ct);

        public ValueTask<EventCursor> GetTailCursorAsync(EventStreamPattern pattern, CancellationToken ct = default) =>
            source.GetTailCursorAsync(pattern, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct)
        {
            PatternReads++;
            return source.ReadAsync(pattern, cursor, ct);
        }
    }

    sealed class ReplacementReadAdapter(FitzAccountRepository evidence) : IAccountProjectionView
    {
        public ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadAsync(
            CheckpointIdentity identity,
            Uuid account,
            CancellationToken ct
        ) => evidence.ReadAsync(identity, account, ct);

        public async ValueTask<Result<AccountProjectionEntry?>> ReadBalanceAsync(
            CheckpointIdentity identity,
            Uuid account,
            CancellationToken ct
        )
        {
            var snapshot = await evidence.ReadBalanceAsync(identity, account, ct);
            return snapshot.Map(entry => entry is null ? null : entry with { Balance = new AccountReadModel(account, 900) });
        }
    }

    /// <summary>Rollback keeps the old snapshot and replay recovers an atomic commit whose response was lost.</summary>
    [Fact]
    public async Task ShouldRecoverBalanceAndEvidenceGivenAbandonedBatchAndLostCommitResponse()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("north");
        var account = Uuid.CreateVersion4();
        var otherAccount = Uuid.CreateVersion4();
        var configuration = new ConfigurationBuilder().Build();
        var drop = new ProjectionResponseLoss();
        await using var app = await fitz.CreateApplicationAsync(builder =>
        {
            _ = builder.Services.AddScoped<IAccountProjectionRepository>(scope => new UnconfirmedAccountProjection<FitzAccountRepository>(
                scope.GetRequiredService<FitzAccountRepository>(), drop));
            _ = builder.AddAccountsFeature(tenant, configuration).AddTransactionsFeature()
                .AddAccountsFitzStorage(configuration);
        }, ct);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, account), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, otherAccount), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([tenant], ct);
        var repository = app.Services.GetRequiredService<FitzAccountRepository>();
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var identity = new CheckpointIdentity(AccountsPortiaExtensions.BalanceProjection.Name,
            EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea));
        var before = (await repository.ReadAsync(identity, account, ct)).Value;
        var otherBefore = (await repository.ReadAsync(identity, otherAccount, ct)).Value;
        _ = await DepositAsync(account, 25, 1);
        _ = await DepositAsync(otherAccount, 40, 1);
        var (source, _) = await DepositAsync(account, 100, 2);
        var history = before.Model!.History with { Latest = source };
        var (otherSource, checkpointSource) = await DepositAsync(otherAccount, 10, 2);
        var otherHistory = otherBefore.Model!.History with { Latest = otherSource };
        var balance = new AccountReadModel(account, 125);
        var otherBalance = new AccountReadModel(otherAccount, 50);

        // Act
        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, before.Checkpoint), ct))
        {
            await repository.SaveBatchAsync(batch.Writes!, [
                new AccountProjectionEntry(balance, history), new AccountProjectionEntry(otherBalance, otherHistory)
            ], ct);
            await ((IProjectionSourceStore)repository).StageCheckpointSourceAsync(batch.Writes!, checkpointSource, ct);
        }

        var rolledBack = (await repository.ReadAsync(identity, account, ct)).Value;
        var otherRolledBack = (await repository.ReadAsync(identity, otherAccount, ct)).Value;
        drop.Armed = true;
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([tenant], ct).AsTask());
        await app.RunUntilIdleAsync([tenant], ct);

        // Assert
        Assert.Equal(before, rolledBack);
        Assert.Equal(otherBefore, otherRolledBack);
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Committing, failure.Stage);
        Assert.True(failure.CommitOutcomeUnknown);
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(identity.Pattern, ct));
        Assert.Equal(new ProjectionSnapshot<AccountProjectionEntry?>(new AccountProjectionEntry(balance, history), identity, checkpoint, checkpointSource),
            (await repository.ReadAsync(identity, account, ct)).Value);
        Assert.Equal(new ProjectionSnapshot<AccountProjectionEntry?>(new AccountProjectionEntry(otherBalance, otherHistory), identity, checkpoint, checkpointSource),
            (await repository.ReadAsync(identity, otherAccount, ct)).Value);

        async ValueTask<(DomainEventPosition Settlement, DomainEventPosition Posting)> DepositAsync(
            Uuid recipient,
            long cents,
            ulong settlementOffset
        )
        {
            var booking = Uuid.CreateVersion4();
            Assert.True((await app.SendAsync(new DepositFunds(tenant, recipient, cents, booking), RequestActor.System, ct)).IsSuccess);
            var settled = await events.ReadRecordAsync(BalancePeriod.StreamFor(tenant, recipient, 0), settlementOffset, ct);
            var posting = await events.ReadRecordAsync(Transaction.StreamFor(tenant, booking), 1, ct);
            Assert.Equal(booking, Assert.IsType<BalanceSettled>(settled?.Event).TransactionId);
            return (DomainEventPosition.FromRecord(settled!), DomainEventPosition.FromRecord(posting!));
        }
    }

    /// <summary>A previous projection generation must rebuild before it serves or advances.</summary>
    [Fact]
    public async Task ShouldRequireRebuildGivenLegacyCheckpointEvidenceWithCurrentSource()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("north");
        var account = Uuid.CreateVersion4();
        await using var app = await CreateApplicationAsync(tenant, ct);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, account), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([tenant], ct);
        var identity = new CheckpointIdentity(AccountsPortiaExtensions.BalanceProjection.Name,
            EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea));
        var repository = app.Services.GetRequiredService<FitzAccountRepository>();
        var before = (await repository.ReadAsync(identity, account, ct)).Value;
        var legacy = new LegacyProjection(app.Services.GetRequiredService<IFitzClientAccessor>().Client.Kv);
        await using (var batch = await legacy.BeginAsync(new ProjectionBatchContext(identity, before.Checkpoint), ct))
        {
            await legacy.StageAsync(batch.Writes!, before.Source!, ct);
            await batch.CommitAsync(before.Checkpoint, ct);
        }

        Assert.True((await app.SendAsync(new DepositFunds(tenant, account, 125, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);

        // Act
        var read = await app.SendAsync(new GetAccount(tenant, account), RequestActor.System, ct);
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([tenant], ct).AsTask());

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, read.Error?.Kind);
        Assert.Contains("rebuild", read.Error?.Message, StringComparison.OrdinalIgnoreCase);
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Contains("rebuild", failure.InnerException?.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before.Checkpoint, await repository.LoadCheckpointAsync(identity, ct));
    }

    sealed class LegacyProjection(IKvClient client)
        : FitzKvProjectionStore(client, "kv://portia/accounts/read-model", AccountsPortiaExtensions.BalanceProjection)
    {
        public ValueTask StageAsync(ProjectionWriteBatch batch, DomainEventPosition source, CancellationToken ct) => WriteBatchValueAsync(batch, "source"u8.ToArray(),
            JsonSerializer.SerializeToUtf8Bytes(source, AccountsJsonContext.Default.DomainEventPosition), ct);
    }

    /// <summary>A successfully captured model remains visible when its checkpoint has no source evidence.</summary>
    [Fact]
    public async Task ShouldReturnCapturedBalanceWithUnknownFreshnessGivenMissingSourceEvidence()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("north");
        var account = Uuid.CreateVersion4();
        await using var app = await CreateApplicationAsync(tenant, ct);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, account), RequestActor.System, ct)).IsSuccess);
        var identity = new CheckpointIdentity(AccountsPortiaExtensions.BalanceProjection.Name,
            EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea));
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var record = await events.ReadRecordAsync(Account.StreamFor(tenant, account), 0, ct);
        var source = DomainEventPosition.FromRecord(record!);
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(identity.Pattern, ct));
        var repository = app.Services.GetRequiredService<FitzAccountRepository>();
        var expected = new AccountReadModel(account, 0);
        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct))
        {
            await repository.SaveAsync(batch.Writes!, expected, new AccountProjectionHistory(source, source), ct);
            await batch.CommitAsync(checkpoint, ct);
        }

        var accounts = app.Services.GetRequiredService<IAccountReadRepository>();

        // Act
        var observation = await accounts.ReadWithFreshnessAsync(tenant, account, ct);

        // Assert
        Assert.True(observation.IsSuccess);
        Assert.Equal(expected, observation.Value.Model);
        Assert.Equal(ProjectionFreshnessStatus.Unknown, observation.Value.Freshness.Status);
        Assert.Equal(ProjectionFreshnessDiagnostic.SourceEvidenceMissing, observation.Value.Freshness.Diagnostic);
    }

    /// <summary>A duplicate writer is a composition error before the processor sees any events.</summary>
    [Fact]
    public async Task ShouldRejectCompositionGivenDuplicateWritePort()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("north");
        var configuration = new ConfigurationBuilder().Build();

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            await using var app = await fitz.CreateApplicationAsync(builder =>
            {
                _ = builder.AddAccountsFeature(tenant, configuration).AddTransactionsFeature().AddAccountsFitzStorage(configuration);
                _ = builder.Services.AddScoped<IAccountProjectionRepository, UnrelatedWriter>();
            }, ct);
        });

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(AccountsPortiaExtensions.BalanceProjection.Name, failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IAccountProjectionRepository), failure.Message, StringComparison.Ordinal);
    }

    sealed class UnrelatedWriter : IAccountProjectionRepository
    {
        public ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
            ProjectionWriteBatch batch,
            Uuid accountId,
            CancellationToken ct
        ) =>
            ValueTask.FromResult<(AccountReadModel?, AccountProjectionHistory?)>((null, null));

        public ValueTask SaveAsync(ProjectionWriteBatch batch, AccountReadModel account, AccountProjectionHistory history, CancellationToken ct) =>
            ValueTask.CompletedTask;

        public ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(ProjectionWriteBatch batch, IReadOnlySet<Uuid> accountIds, CancellationToken ct) =>
            throw new InvalidOperationException("Only the registered projection store can load this batch.");

        public ValueTask SaveBatchAsync(ProjectionWriteBatch batch, IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct) =>
            throw new InvalidOperationException("Only the registered projection store can save this batch.");
    }

    /// <summary>Reads the projection after a deposit updates the previously committed balance.</summary>
    [Fact]
    public async Task ShouldReadLatestBalanceGivenUpdatedAccount()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("north");
        var account = Uuid.CreateVersion4();
        await using var app = await CreateApplicationAsync(tenant, ct);
        var reader = app.Services.GetRequiredService<IAccountReadRepository>();
        var opened = await app.SendAsync(new OpenAccount(tenant, account), RequestActor.System, ct);
        Assert.True((await app.SendAsync(new DepositFunds(tenant, account, 500, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([tenant], ct);
        var openingBalance = await reader.GetAsync(tenant, account, ct);

        // Act
        var deposited = await app.SendAsync(new DepositFunds(tenant, account, 125, Uuid.CreateVersion4()), RequestActor.System, ct);
        await app.RunUntilIdleAsync([tenant], ct);
        var balance = await reader.GetAsync(tenant, account, ct);

        // Assert
        Assert.True(opened.IsSuccess);
        Assert.Equal(new AccountReadModel(account, 500), openingBalance.Value);
        Assert.True(deposited.IsSuccess);
        Assert.Equal(new AccountReadModel(account, 625), balance.Value);
    }

    /// <summary>The freshness sample uses the checkpoint captured with the balance even if the projector advances first.</summary>
    [Fact]
    public async Task ShouldMeasureCapturedBalanceGivenProjectionAdvancesBeforeSampling()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("north");
        var account = Uuid.CreateVersion4();
        var configuration = new ConfigurationBuilder().Build();
        await using var app = await fitz.CreateApplicationAsync(builder =>
        {
            _ = builder.Services.AddScoped<ProgressAfterProjection>();
            _ = builder.Services.AddScoped<IDomainEventProgressReader>(provider => provider.GetRequiredService<ProgressAfterProjection>());
            _ = builder.AddAccountsFeature(tenant, configuration).AddTransactionsFeature().AddAccountsFitzStorage(configuration);
        }, ct);
        var repository = app.Services.GetRequiredService<FitzAccountRepository>();
        var accounts = app.Services.GetRequiredService<IAccountReadRepository>();
        var progress = app.Services.GetRequiredService<ProgressAfterProjection>();
        var identity = new CheckpointIdentity(AccountsPortiaExtensions.BalanceProjection.Name,
            EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea));
        Assert.True((await app.SendAsync(new OpenAccount(tenant, account), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new DepositFunds(tenant, account, 500, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([tenant], ct);
        var opening = (await repository.ReadAsync(identity, account, ct)).Value;
        Assert.True((await app.SendAsync(new DepositFunds(tenant, account, 125, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);
        progress.Advance = token => app.RunUntilIdleAsync([tenant], token);

        // Act
        var observation = await accounts.ReadWithFreshnessAsync(tenant, account, ct);

        // Assert
        var latest = (await repository.ReadAsync(identity, account, ct)).Value;
        Assert.Equal(new AccountReadModel(account, 625), latest.Model?.Balance);
        Assert.NotEqual(opening.Checkpoint, latest.Checkpoint);
        Assert.Equal(opening.Checkpoint.Cursor, Assert.Single(progress.Positions));
        Assert.Equal(new AccountReadModel(account, 500), observation.Value.Model);
        Assert.Equal(ProjectionFreshnessStatus.Behind, observation.Value.Freshness.Status);
        Assert.Equal(3UL, observation.Value.Freshness.PendingEvents);
    }

    sealed class ProgressAfterProjection(IDomainEventReader reader) : IDomainEventProgressReader
    {
        internal Func<CancellationToken, ValueTask> Advance { get; set; } = _ => ValueTask.CompletedTask;
        internal List<EventCursor> Positions { get; } = [];

        public async ValueTask<EventStreamProgress> GetProgressAsync(EventStreamPattern pattern, EventCursor position, CancellationToken ct)
        {
            Positions.Add(position);
            await Advance(ct);
            return await ((IDomainEventProgressReader)reader).GetProgressAsync(pattern, position, ct);
        }
    }

    /// <summary>Each tenant reads its own balance when tenants use the same account identifier.</summary>
    [Fact]
    public async Task ShouldReadTenantBalanceGivenSameAccountInTwoTenants()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var north = new TenantId("north");
        var south = new TenantId("south");
        var account = Uuid.CreateVersion4();
        await using var app = await CreateApplicationAsync(north, ct);
        var events = app.Services.GetRequiredService<IEventStore>();
        var owner = new ActorAttribution("account-owner", "accounts.test");

        foreach (var (tenant, amount) in new[] { (north, 625L), (south, 250L) })
        {
            var transaction = Uuid.CreateVersion4();
            await events.AppendAsync(Account.StreamFor(tenant, account), 0,
                [DomainEventSeed.Attach(new AccountOpened(owner), account, 1)], ct);
            await events.AppendAsync(Transaction.StreamFor(tenant, transaction), 0,
                [DomainEventSeed.Attach(new TransactionPosted(account, amount), transaction, 1)], ct);
        }

        var accounts = app.Services.GetRequiredService<IAccountReadRepository>();
        await app.RunUntilIdleAsync([north, south], ct);

        // Act
        var northBalance = await accounts.ReadWithFreshnessAsync(north, account, ct);
        var southBalance = await accounts.ReadWithFreshnessAsync(south, account, ct);

        // Assert
        Assert.Equal(new AccountReadModel(account, 625), northBalance.Value.Model);
        Assert.Equal(new AccountReadModel(account, 250), southBalance.Value.Model);
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, northBalance.Value.Freshness.Status);
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, southBalance.Value.Freshness.Status);
    }

    ValueTask<ApplicationFixture> CreateApplicationAsync(TenantId tenant, CancellationToken ct)
    {
        var configuration = new ConfigurationBuilder().Build();
        return fitz.CreateApplicationAsync(builder => builder
            .AddAccountsFeature(tenant, configuration)
            .AddTransactionsFeature()
            .AddAccountsFitzStorage(configuration), ct);
    }
}
