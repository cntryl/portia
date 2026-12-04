using System;
using Microsoft.Extensions.Configuration;

namespace Portia.Accounts.Core.Tests;

/// <summary>Exercises the Account feature through its shared composition and Portia's real request lifecycle.</summary>
public sealed class AccountFeatureTests
{
    static readonly TenantId Tenant = new("tenant-a");
    static readonly Uuid AccountId = Uuid.CreateVersion4();

    /// <summary>A pause preserves the outcome of a deposit that already committed.</summary>
    [Fact]
    public async Task ShouldConfirmAcceptedDepositGivenRetryWhilePaused()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        await using var app = CreateFixture(configuration: configuration);
        var actor = AccountActor(AccountId);
        var deposit = new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4());
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, AccountId, 500), actor, ct)).IsSuccess);
        Assert.True((await app.SendAsync(deposit, actor, ct)).IsSuccess);
        configuration["Accounts:Paused"] = "true";

        // Act
        var repeat = await app.SendAsync(deposit, actor, ct);

        // Assert
        Assert.True(repeat.IsSuccess);
        var account = await app.Services.GetRequiredService<IAggregateReader>().HydrateAsync(new Account(Tenant, AccountId), ct);
        Assert.Equal(625, account.BalanceCents);
    }

    /// <summary>A deposit can be repeated even if another deposit has since committed.</summary>
    [Fact]
    public async Task ShouldCreditDepositOnceGivenRetryAfterAnotherDeposit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateFixture();
        var actor = AccountActor(AccountId);
        var deposit = new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4());
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, AccountId, 500), actor, ct)).IsSuccess);
        Assert.True((await app.SendAsync(deposit, actor, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new DepositFunds(Tenant, AccountId, 70, Uuid.CreateVersion4()), actor, ct)).IsSuccess);

        // Act
        var repeat = await app.SendAsync(deposit, actor, ct);

        // Assert
        Assert.True(repeat.IsSuccess);
        var account = await app.Services.GetRequiredService<IAggregateReader>().HydrateAsync(new Account(Tenant, AccountId), ct);
        Assert.Equal(695, account.BalanceCents);
    }

    /// <summary>A deposit decision requires looking for that operation during hydration.</summary>
    [Fact]
    public void ShouldRejectDepositGivenAccountLoadedWithoutOperationIdentity()
    {
        // Arrange
        var scenario = new AggregateScenario<Account>(new Account(Tenant, AccountId)).Given(new AccountOpened(500));
        var actor = new ActorAttribution("account-test-user", "https://accounts.example.test");

        // Act
        var error = Record.Exception(() => scenario.WhenCommitOnSuccess(account => account.Deposit(125, actor)));

        // Assert
        Assert.Contains("deposit ID", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    /// <summary>The original deposit binds its amount and actor to its operation identity.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectReusedDepositIdGivenDifferentTerms(bool differentActor)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateFixture();
        var actor = AccountActor(AccountId);
        var deposit = new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4());
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, AccountId, 500), actor, ct)).IsSuccess);
        Assert.True((await app.SendAsync(deposit, actor, ct)).IsSuccess);
        var attempt = differentActor ? deposit : deposit with { AmountCents = 250 };
        var caller = differentActor ? AccountActor(Tenant.Value, AccountId, "other-account-user") : actor;

        // Act
        var result = await app.SendAsync(attempt, caller, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Conflict, result.Error?.Kind);
        var account = await app.Services.GetRequiredService<IAggregateReader>().HydrateAsync(new Account(Tenant, AccountId), ct);
        Assert.Equal(625, account.BalanceCents);
    }

    /// <summary>A write pause leaves the account balance available.</summary>
    [Fact]
    public async Task ShouldServeBalanceGivenPausedAccountCommands()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Accounts:Paused"] = "true" })
            .Build();
        var balance = new AccountReadModel(AccountId, 500);
        await using var app = CreateFixture(balance, configuration);

        // Act
        var result = await app.SendAsync(new GetAccount(Tenant, AccountId), AccountActor(AccountId), ct);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(balance, result.Value);
    }

    /// <summary>A repeat matches the opening balance even after later state changes.</summary>
    [Fact]
    public async Task ShouldConfirmIdenticalOpenGivenAccountWithLaterDeposits()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = CreateFixture();
        var actor = AccountActor(AccountId);
        var request = new OpenAccount(Tenant, AccountId, 500);
        var opened = await fixture.SendAsync(request, actor, cancellationToken);
        Assert.True((await fixture.SendAsync(new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4()), actor, cancellationToken)).IsSuccess);

        // Act
        var repeated = await fixture.SendAsync(request, actor, cancellationToken);
        var different = await fixture.SendAsync(request with { InitialBalanceCents = 625 }, actor, cancellationToken);

        // Assert
        Assert.Equal(PortiaCreateOutcomeKind.Created, opened.Value.Kind);
        Assert.Equal(PortiaCreateOutcomeKind.Repeated, repeated.Value.Kind);
        Assert.Equal(RequestErrorKind.Conflict, different.Error?.Kind);
    }

    /// <summary>An authorized account owner can see the new balance after a deposit is processed.</summary>
    [Fact]
    public async Task ShouldReturnUpdatedBalanceGivenCommittedDeposit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = CreateFixture();
        var actor = AccountActor(AccountId);
        Assert.True((await fixture.SendAsync(new OpenAccount(Tenant, AccountId, 500), actor, ct)).IsSuccess);
        Assert.True((await fixture.SendAsync(new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4()), actor, ct)).IsSuccess);

        await fixture.RunUntilIdleAsync([Tenant], ct);

        // Act
        var account = await fixture.SendAsync(new GetAccount(Tenant, AccountId), actor, ct);

        // Assert
        Assert.True(account.IsSuccess);
        Assert.Equal(new AccountReadModel(AccountId, 625), account.Value);
    }

    /// <summary>Pausing account operations prevents deposits from changing the balance.</summary>
    [Fact]
    public async Task ShouldKeepBalanceUnchangedGivenPausedOperationsWhenDepositing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        await using var fixture = CreateFixture(configuration: configuration);
        var actor = AccountActor(AccountId);
        Assert.True((await fixture.SendAsync(new OpenAccount(Tenant, AccountId, 500), actor, ct)).IsSuccess);
        configuration["Accounts:Paused"] = "true";

        // Act
        var deposit = await fixture.SendAsync(new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4()), actor, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Conflict, deposit.Error?.Kind);
        var account = await fixture.Services.GetRequiredService<IAggregateReader>().HydrateAsync(new Account(Tenant, AccountId), ct);
        Assert.Equal(500, account.BalanceCents);
    }

    /// <summary>An actor's grant for another account cannot authorize a deposit to this account.</summary>
    [Fact]
    public async Task ShouldKeepBalanceUnchangedGivenGrantForAnotherAccountWhenDepositing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = CreateFixture();
        var owner = AccountActor(AccountId);
        var otherAccount = AccountActor(Uuid.CreateVersion4());
        Assert.True((await fixture.SendAsync(new OpenAccount(Tenant, AccountId, 500), owner, ct)).IsSuccess);

        // Act
        var deposit = await fixture.SendAsync(new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4()), otherAccount, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Forbidden, deposit.Error?.Kind);
        var account = await fixture.Services.GetRequiredService<IAggregateReader>().HydrateAsync(new Account(Tenant, AccountId), ct);
        Assert.Equal(500, account.BalanceCents);
    }

    /// <summary>A grant for an account identifier does not include the same identifier in another tenant.</summary>
    [Fact]
    public async Task ShouldDenyRequestGivenActorTenantDifferentFromRequestTenant()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = CreateFixture(readModel: new AccountReadModel(AccountId, 625));
        var actor = AccountActor(AccountId);

        // Act
        var result = await fixture.SendAsync(new GetAccount(new TenantId("tenant-b"), AccountId), actor, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Forbidden, result.Error?.Kind);
    }

    /// <summary>Opening an account requires its tenant to be served by the feature.</summary>
    [Fact]
    public async Task ShouldRejectRequestGivenTenantOutsideConfiguredProjectorScope()
    {
        // Arrange
        await using var fixture = CreateFixture();

        // Act
        var result = await fixture.SendAsync(new OpenAccount(new TenantId("tenant-b"), AccountId, 500), RequestActor.System,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Validation, result.Error?.Kind);
    }

    /// <summary>The query returns the stored read model for this tenant's account.</summary>
    [Fact]
    public async Task ShouldReturnReadModelGivenProjectedAccountWhenQueryingThroughHandler()
    {
        // Arrange
        var readModel = new AccountReadModel(AccountId, 625);
        await using var fixture = CreateFixture(readModel: readModel);

        // Act
        var result = await fixture.SendAsync(new GetAccount(Tenant, AccountId), AccountActor(AccountId),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(readModel, result.Value);
    }

    /// <summary>The aggregate enforces positive deposits independently of guards and transports.</summary>
    [Fact]
    public void ShouldKeepBalanceUnchangedGivenZeroDepositWhenDepositing()
    {
        // Arrange
        var scenario = new AggregateScenario<Account>(new Account(Tenant, AccountId, Uuid.CreateVersion4()))
            .Given(new AccountOpened(500));

        // Act
        var result = scenario.WhenCommitOnSuccess(account => account.Deposit(0, new ActorAttribution("account-test-user", "https://accounts.example.test")));

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Validation, result.Error!.Kind);
        Assert.Equal(500, scenario.Aggregate.BalanceCents);
        Assert.Empty(scenario.PendingEvents);
    }

    /// <summary>The projector folds account events through its pure reducer into the read repository.</summary>
    [Fact]
    public async Task ShouldProjectReadModelGivenOpeningAndDepositEvents()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var opened = new AccountOpened(500);
        var deposited = new FundsDeposited(125);
        var scenario = new ProjectorScenario(Tenant).Given(AccountId, opened, deposited);
        var accounts = new InMemoryAccountRepository(Tenant, null);
        var identity = new CheckpointIdentity(AccountFeature.ProjectorName,
            EventStreamPattern.ForPattern(Tenant.Value, AccountFeature.StreamArea));

        // Act
        await scenario.RunAsync<AccountProjector>(builder =>
        {
            _ = builder.Services.AddSingleton(accounts);
            _ = builder.AddAccountProjection<InMemoryAccountRepository>();
        }, cancellationToken);

        // Assert
        var (balance, history) = await accounts.GetForUpdateAsync(AccountId, cancellationToken);
        Assert.Equal(new AccountReadModel(AccountId, 625), balance);
        Assert.Equal(opened.Metadata.EventId, history?.Opening.EventId);
        Assert.Equal(deposited.Metadata.EventId, history?.Latest.EventId);
        Assert.NotEqual(ProjectionCheckpoint.Start, await accounts.LoadCheckpointAsync(identity, cancellationToken));
    }

    static ApplicationFixture CreateFixture(AccountReadModel? readModel = null, IConfiguration? configuration = null) =>
        new(portia =>
        {
            var accounts = new InMemoryAccountRepository(Tenant, readModel);
            _ = portia.Services.AddSingleton<IAccountReadRepository>(accounts);
            _ = portia.Services.AddSingleton(accounts);
            _ = portia.AddAccountsFeature(Tenant, configuration ?? new ConfigurationBuilder().Build())
                .AddAccountProjection<InMemoryAccountRepository>();
        });

    static ClaimsPrincipal AccountActor(Uuid accountId) => AccountActor(Tenant.Value, accountId);

    static ClaimsPrincipal AccountActor(string tenant, Uuid accountId, string subject = "account-test-user") => new(new ClaimsIdentity(
        [new Claim("account_id", accountId.ToString()),
            new Claim("tenant_id", tenant),
            new Claim("sub", subject, ClaimValueTypes.String, "https://accounts.example.test")],
        "AccountTests"));

    sealed class InMemoryAccountRepository(TenantId servedTenant, AccountReadModel? initial)
        : InMemoryProjectionStore, IAccountReadRepository, IAccountProjectionRepository
    {
        readonly Dictionary<Uuid, AccountReadModel> _accounts = initial is null
            ? []
            : new Dictionary<Uuid, AccountReadModel> { [initial.AccountId] = initial };
        readonly Dictionary<Uuid, AccountProjectionHistory> _history = [];

        public ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
            ValueTask.FromResult<Result<AccountReadModel>>(tenant == servedTenant && _accounts.TryGetValue(accountId, out var balance)
                ? balance
                : RequestError.NotFound("The account was not found."));

        public ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
            Uuid accountId,
            CancellationToken ct
        ) =>
            ValueTask.FromResult((_accounts.GetValueOrDefault(accountId), _history.GetValueOrDefault(accountId)));

        public ValueTask SaveAsync(AccountReadModel account, AccountProjectionHistory history, CancellationToken ct)
        {
            _accounts[account.AccountId] = account;
            _history[account.AccountId] = history;
            return ValueTask.CompletedTask;
        }
    }
}
