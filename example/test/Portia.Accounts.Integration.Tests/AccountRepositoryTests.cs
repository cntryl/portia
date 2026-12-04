using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
            _ = builder.AddAccountsFeature(tenant, configuration).AddAccountsFitzStorage(configuration);
        }, ct);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, account, 500), RequestActor.System, ct)).IsSuccess);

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
        var opened = await app.SendAsync(new OpenAccount(tenant, account, 500), RequestActor.System, ct);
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
        await events.AppendAsync(new EventStreamAddress(north.Value, AccountFeature.StreamArea, account.ToString()), 0,
            [DomainEventSeed.Attach(new AccountOpened(625), account, 1)], ct);
        await events.AppendAsync(new EventStreamAddress(south.Value, AccountFeature.StreamArea, account.ToString()), 0,
            [DomainEventSeed.Attach(new AccountOpened(250), account, 1)], ct);
        var accounts = app.Services.GetRequiredService<FitzAccountRepository>();
        CheckpointIdentity Identity(TenantId tenant) =>
            new(AccountFeature.ProjectorName, EventStreamPattern.ForPattern(tenant.Value, AccountFeature.StreamArea));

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
            .AddAccountsFitzStorage(configuration), ct);
    }
}
