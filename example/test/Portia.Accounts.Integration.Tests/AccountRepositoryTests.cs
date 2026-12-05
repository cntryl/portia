using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portia.Accounts.Common.Features.Transactions.Commands;
using Portia.Accounts.Common.Features.Transactions.Events;
using Portia.Accounts.Core.Features.Accounts.Aggregates;
using Portia.Accounts.Core.Features.Transactions;
using Portia.Accounts.Core.Features.Transactions.Aggregates;

[assembly: AssemblyFixture(typeof(FitzTestFixture))]

namespace Portia.Accounts.Integration.Tests;

/// <summary>Exercises application-owned account storage with real Fitz.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountRepositoryTests(FitzTestFixture fitz)
{
    /// <summary>Projection writes use the repository that owns the checkpoint.</summary>
    [Fact]
    public async Task ShouldCommitBalanceGivenAnUnrelatedWriterRegistration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("north");
        var account = Uuid.CreateVersion4();
        var configuration = new ConfigurationBuilder().Build();
        await using var app = await fitz.CreateApplicationAsync(builder =>
        {
            _ = builder.Services.AddSingleton<IAccountProjectionRepository>(new UnrelatedWriter());
            _ = builder.AddAccountsFeature(tenant, configuration).AddTransactionsFeature().AddAccountsFitzStorage(configuration);
        }, ct);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, account), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new DepositFunds(tenant, account, 500, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);

        // Act
        await app.RunUntilIdleAsync([tenant], ct);

        // Assert
        var reader = app.Services.GetRequiredService<IAccountReadRepository>();
        Assert.Equal(new AccountReadModel(account, 500), (await reader.GetAsync(tenant, account, ct)).Value);
    }

    sealed class UnrelatedWriter : IAccountProjectionRepository
    {
        public ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
            Uuid accountId,
            CancellationToken ct
        ) =>
            ValueTask.FromResult<(AccountReadModel?, AccountProjectionHistory?)>((null, null));

        public ValueTask SaveAsync(AccountReadModel account, AccountProjectionHistory history, CancellationToken ct) =>
            ValueTask.CompletedTask;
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
        var accounts = app.Services.GetRequiredService<IFreshness<AccountLookup, AccountReadModel?>>();
        var progress = app.Services.GetRequiredService<ProgressAfterProjection>();
        var identity = new CheckpointIdentity(AccountsPortiaExtensions.ProjectorName,
            EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea));
        Assert.True((await app.SendAsync(new OpenAccount(tenant, account), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new DepositFunds(tenant, account, 500, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([tenant], ct);
        var opening = (await repository.ReadAsync(identity, account, ct)).Value;
        Assert.True((await app.SendAsync(new DepositFunds(tenant, account, 125, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);
        progress.Advance = token => app.RunUntilIdleAsync([tenant], token);

        // Act
        var observation = await accounts.ObserveAsync(new AccountLookup(tenant, account), ct);

        // Assert
        var latest = (await repository.ReadAsync(identity, account, ct)).Value;
        Assert.Equal(new AccountReadModel(account, 625), latest.Balance);
        Assert.NotEqual(opening.Checkpoint, latest.Checkpoint);
        Assert.Equal(opening.Checkpoint.Cursor, Assert.Single(progress.Positions));
        Assert.Equal(new AccountReadModel(account, 500), observation.Value.Model);
        Assert.Equal(ProjectionFreshnessStatus.Behind, observation.Value.Freshness.Status);
        Assert.Equal(1UL, observation.Value.Freshness.PendingEvents);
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

        var accounts = app.Services.GetRequiredService<FitzAccountRepository>();
        CheckpointIdentity Identity(TenantId tenant) =>
            new(AccountsPortiaExtensions.ProjectorName, EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea));

        // Act
        await app.RunUntilIdleAsync([north, south], ct);

        // Assert
        var northBalance = await accounts.ReadAsync(Identity(north), account, ct);
        var southBalance = await accounts.ReadAsync(Identity(south), account, ct);
        Assert.Equal(new AccountReadModel(account, 625), northBalance.Value.Balance);
        Assert.Equal(new AccountReadModel(account, 250), southBalance.Value.Balance);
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
