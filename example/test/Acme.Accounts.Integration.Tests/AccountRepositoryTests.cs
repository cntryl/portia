using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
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
        var identity = ProjectionIdentity(tenant);
        await using var app = await fitz.CreateApplicationAsync(builder =>
        {
            _ = builder.Services.AddScoped<IAccountProjectionView, ReplacementReadAdapter>();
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
        var reader = app.Services.GetRequiredService<IDomainEventReader>();
        Assert.NotEqual(ProjectionCheckpoint.Start, committed);
        Assert.Equal(await reader.GetTailCursorAsync(identity.Pattern, ct), snapshot.Checkpoint.Cursor);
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
            _ = builder.Services.AddScoped(scope => new FitzAccountRepository(
                ProjectionCommitReplyProbe.CreateClient(scope.GetRequiredService<IFitzClientAccessor>().Client.Kv, drop),
                ProjectionRoute, AccountsPortiaExtensions.BalanceProjection.ForVersion(AccountsPortiaExtensions.BalanceVersion)));
            _ = builder.AddAccountsFeature(tenant, configuration).AddTransactionsFeature()
                .AddAccountsFitzStorage(configuration);
        }, ct);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, account), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, otherAccount), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([tenant], ct);
        var repository = app.Services.GetRequiredService<FitzAccountRepository>();
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var identity = ProjectionIdentity(tenant);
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
        var native = new NativeProjectionProbe(app.Services.GetRequiredService<IFitzClientAccessor>().Client.Kv);
        await using (var batch = await native.OpenGenerationAsync(identity, ct))
        {
            await batch.PutAsync(Encoding.UTF8.GetBytes("account\0" + account),
                FitzBalanceReadTests.Encode(new AccountProjectionEntry(balance, history), AccountsJsonContext.Default.AccountProjectionEntry), ct);
            await batch.PutAsync(Encoding.UTF8.GetBytes("account\0" + otherAccount),
                FitzBalanceReadTests.Encode(new AccountProjectionEntry(otherBalance, otherHistory), AccountsJsonContext.Default.AccountProjectionEntry), ct);
            await batch.PutAsync(ProgressKey(identity), FitzBalanceReadTests.EncodeProgress(before.Checkpoint, checkpointSource), ct);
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
        var identity = ProjectionIdentity(tenant);
        var repository = app.Services.GetRequiredService<FitzAccountRepository>();
        var before = (await repository.ReadAsync(identity, account, ct)).Value;
        var native = new NativeProjectionProbe(app.Services.GetRequiredService<IFitzClientAccessor>().Client.Kv);
        await using (var transaction = await native.OpenGenerationAsync(identity, ct))
        {
            await transaction.PutAsync("source"u8.ToArray(),
                JsonSerializer.SerializeToUtf8Bytes(before.Source!, AccountsJsonContext.Default.DomainEventPosition), ct);
            await transaction.PutAsync(ProgressKey(identity), FitzBalanceReadTests.EncodeProgress(before.Checkpoint, null), ct);
            await transaction.CommitAsync(KvDurability.Sync, ct);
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
        var identity = ProjectionIdentity(tenant);
        await app.RunUntilIdleAsync([tenant], ct);
        var repository = app.Services.GetRequiredService<FitzAccountRepository>();
        var before = (await repository.ReadAsync(identity, account, ct)).Value;
        var expected = new AccountReadModel(account, 0);
        var native = new NativeProjectionProbe(app.Services.GetRequiredService<IFitzClientAccessor>().Client.Kv);
        await using (var transaction = await native.OpenGenerationAsync(identity, ct))
        {
            await transaction.PutAsync(ProgressKey(identity), FitzBalanceReadTests.EncodeProgress(before.Checkpoint, null), ct);
            await transaction.CommitAsync(KvDurability.Sync, ct);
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
        var identity = ProjectionIdentity(tenant);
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

    const string ProjectionRoute = "kv://portia/accounts/read-model";

    static CheckpointIdentity ProjectionIdentity(TenantId tenant) =>
        AccountsPortiaExtensions.BalanceProjection.ForVersion(AccountsPortiaExtensions.BalanceVersion).BindTenant(tenant).Checkpoint;

    static ReadOnlyMemory<byte> ProgressKey(CheckpointIdentity identity) =>
        Encoding.UTF8.GetBytes(string.Join('\0', "checkpoint", identity.ComponentName, identity.Pattern, identity.RebuildId));

    sealed class NativeProjectionProbe : FitzKvProjectionStore
    {
        readonly IKvClient _client;

        internal NativeProjectionProbe(IKvClient client)
            : base(client, ProjectionRoute, AccountsPortiaExtensions.BalanceProjection)
        {
            _client = client;
        }

        internal async Task<IKvTransaction> OpenGenerationAsync(CheckpointIdentity identity, CancellationToken ct)
        {
            string route;

            await using (var read = await BeginReadAsync(identity, ct))
                route = read.Route;

            return await _client.BeginAsync(route, KvMode.ReadWrite, ct);
        }
    }

    /// <summary>Transport fault injection keeps the real repository in charge of versioning and writes.</summary>
    public class ProjectionCommitReplyProbe : DispatchProxy
    {
        object _inner = null!;
        ProjectionResponseLoss _loss = null!;
        bool _projectionBatch;

        internal static IKvClient CreateClient(IKvClient client, ProjectionResponseLoss loss)
        {
            var proxy = Create<IKvClient, ProjectionCommitReplyProbe>();
            Initialize(proxy, client, loss);
            return proxy;
        }

        static void Initialize(object proxy, object inner, ProjectionResponseLoss loss)
        {
            var probe = (ProjectionCommitReplyProbe)proxy;
            probe._inner = inner;
            probe._loss = loss;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);

            try
            {
                var result = targetMethod.Invoke(_inner, args);

                if (targetMethod.Name == nameof(IKvClient.BeginAsync) &&
                    args is [_, KvMode.ReadWrite, _])
                {
                    return WrapAsync((Task<IKvTransaction>)result!);
                }

                if (targetMethod.Name == nameof(IKvTransaction.GetAsync) &&
                    args is [ReadOnlyMemory<byte> key, _] && key.Span.StartsWith("checkpoint\0"u8))
                {
                    _projectionBatch = true;
                }

                return _projectionBatch && _loss.Armed && targetMethod.Name == nameof(IKvTransaction.CommitAsync)
                    ? LoseReplyAsync((Task)result!)
                    : result;
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }

        async Task<IKvTransaction> WrapAsync(Task<IKvTransaction> transaction)
        {
            var proxy = Create<IKvTransaction, ProjectionCommitReplyProbe>();
            Initialize(proxy, await transaction, _loss);
            return proxy;
        }

        async Task LoseReplyAsync(Task commit)
        {
            _loss.Armed = false;
            await commit;
            throw new IOException("Projection committed before the response was lost.");
        }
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
