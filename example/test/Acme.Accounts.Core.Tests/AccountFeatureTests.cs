using System;
using System.Linq;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Accounts.Authorization;
using Acme.Accounts.Core.Features.Accounts.Projectors;
using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Microsoft.Extensions.Configuration;

namespace Acme.Accounts.Core.Tests;

/// <summary>Exercises the Account feature through its shared composition and Portia's real request lifecycle.</summary>
public sealed class AccountFeatureTests
{
    static readonly TenantId Tenant = new("tenant-a");
    static readonly Uuid AccountId = Uuid.CreateVersion4();

    /// <summary>A deposit posted through an already-hydrated transaction records the host's clock and actor.</summary>
    [Fact]
    public async Task ShouldRecordExecutionMetadataGivenNewDeposit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var actor = AccountActor(AccountId);
        var deposit = new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4());
        await using var app = CreateFixture(configure: builder =>
            builder.Services.AddSingleton<TimeProvider>(new PostingClock()));
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, AccountId), actor, ct)).IsSuccess);

        // Act
        var result = await app.SendAsync(deposit, actor, ct);

        // Assert
        Assert.True(result.IsSuccess);
        var record = await events.ReadRecordAsync(Transaction.StreamFor(Tenant, deposit.RequestId), 1, ct);
        var metadata = Assert.IsType<TransactionPosted>(record?.Event).Metadata;
        Assert.Equal(DateTimeOffset.UnixEpoch, metadata.OccurredOn);
        Assert.Equal(new ActorAttribution("account-test-user", "https://accounts.example.test"), metadata.Actor);
        Assert.Equal(deposit.RequestId, metadata.CausationId);
        Assert.NotNull(metadata.ExecutionId);
    }

    sealed class PostingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    /// <summary>Posting activity leaves the account's ownership stream bounded.</summary>
    [Fact]
    public async Task ShouldKeepAccountHistoryBoundedGivenMultiplePostings()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateFixture();
        var actor = AccountActor(AccountId);
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, AccountId), actor, ct)).IsSuccess);
        var first = new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4());
        var second = new DepositFunds(Tenant, AccountId, 75, Uuid.CreateVersion4());

        // Act
        var credited = await app.SendAsync(first, actor, ct);
        var creditedAgain = await app.SendAsync(second, actor, ct);

        // Assert
        Assert.True(credited.IsSuccess);
        Assert.True(creditedAgain.IsSuccess);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Account.StreamFor(Tenant, AccountId), [EventAssert.Expect<AccountOpened>()], ct);
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, first.RequestId),
            [EventAssert.Expect<TransactionRequested>(),
                EventAssert.Expect<TransactionPosted>(posting => posting.AccountId == AccountId && posting.AmountCents == first.AmountCents)], ct);
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, second.RequestId),
            [EventAssert.Expect<TransactionRequested>(),
                EventAssert.Expect<TransactionPosted>(posting => posting.AccountId == AccountId && posting.AmountCents == second.AmountCents)], ct);
    }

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
        await OpenFundedAsync(app, actor, ct);
        Assert.True((await app.SendAsync(deposit, actor, ct)).IsSuccess);
        configuration["Accounts:Paused"] = "true";

        // Act
        var repeat = await app.SendAsync(deposit, actor, ct);

        // Assert
        Assert.True(repeat.IsSuccess);
        Assert.Equal(625, await ReadPostedBalanceAsync(app, ct));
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
        await OpenFundedAsync(app, actor, ct);
        Assert.True((await app.SendAsync(deposit, actor, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new DepositFunds(Tenant, AccountId, 70, Uuid.CreateVersion4()), actor, ct)).IsSuccess);

        // Act
        var repeat = await app.SendAsync(deposit, actor, ct);

        // Assert
        Assert.True(repeat.IsSuccess);
        Assert.Equal(695, await ReadPostedBalanceAsync(app, ct));
    }

    /// <summary>A posting requires a committed ownership record.</summary>
    [Fact]
    public async Task ShouldDeclineDepositGivenNoAccountOpening()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = CreateFixture();
        var deposit = new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4());

        // Act
        var result = await fixture.SendAsync(deposit, AccountActor(AccountId), ct);

        // Assert
        Assert.Equal(RequestErrorKind.NotFound, result.Error?.Kind);
        var events = fixture.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, deposit.RequestId), [], ct);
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
        await OpenFundedAsync(app, actor, ct);
        Assert.True((await app.SendAsync(deposit, actor, ct)).IsSuccess);
        var attempt = differentActor ? deposit : deposit with { AmountCents = 250 };
        var caller = differentActor ? AccountActor(Tenant.Value, AccountId, "other-account-user") : actor;

        // Act
        var result = await app.SendAsync(attempt, caller, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Conflict, result.Error?.Kind);
        Assert.Equal(625, await ReadPostedBalanceAsync(app, ct));
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, deposit.RequestId),
            [EventAssert.Expect<TransactionRequested>(intent => intent.AmountCents == 125 &&
                intent.Metadata.Actor == new ActorAttribution("account-test-user", "https://accounts.example.test")),
                EventAssert.Expect<TransactionPosted>(posting => posting.AmountCents == 125)], ct);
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

    /// <summary>A repeat confirms the original owner even after postings.</summary>
    [Fact]
    public async Task ShouldConfirmIdenticalOpenGivenAccountWithLaterDeposits()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = CreateFixture();
        var actor = AccountActor(AccountId);
        var request = new OpenAccount(Tenant, AccountId);
        var opened = await fixture.SendAsync(request, actor, cancellationToken);
        Assert.True((await fixture.SendAsync(new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4()), actor, cancellationToken)).IsSuccess);

        // Act
        var repeated = await fixture.SendAsync(request, actor, cancellationToken);
        var different = await fixture.SendAsync(request, AccountActor(Tenant.Value, AccountId, "different-owner"), cancellationToken);

        // Assert
        Assert.Equal(PortiaCreateOutcomeKind.Created, opened.Value.Kind);
        Assert.Equal(PortiaCreateOutcomeKind.Repeated, repeated.Value.Kind);
        Assert.Equal(RequestErrorKind.Conflict, different.Error?.Kind);
        var events = fixture.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Account.StreamFor(Tenant, AccountId),
            [EventAssert.Expect<AccountOpened>(opened => opened.Owner ==
                new ActorAttribution("account-test-user", "https://accounts.example.test"))], cancellationToken);
    }

    /// <summary>An authorized account owner can see the new balance after a deposit is processed.</summary>
    [Fact]
    public async Task ShouldReturnUpdatedBalanceGivenCommittedDeposit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = CreateFixture();
        var actor = AccountActor(AccountId);
        await OpenFundedAsync(fixture, actor, ct);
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
        await OpenFundedAsync(fixture, actor, ct);
        configuration["Accounts:Paused"] = "true";

        // Act
        var deposit = await fixture.SendAsync(new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4()), actor, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Conflict, deposit.Error?.Kind);
        Assert.Equal(500, await ReadPostedBalanceAsync(fixture, ct));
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
        await OpenFundedAsync(fixture, owner, ct);

        // Act
        var deposit = await fixture.SendAsync(new DepositFunds(Tenant, AccountId, 125, Uuid.CreateVersion4()), otherAccount, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Forbidden, deposit.Error?.Kind);
        Assert.Equal(500, await ReadPostedBalanceAsync(fixture, ct));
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
        var result = await fixture.SendAsync(new OpenAccount(new TenantId("tenant-b"), AccountId), RequestActor.System,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Validation, result.Error?.Kind);
    }

    /// <summary>Authorization and tenant scope each stop the command before the handler can load its aggregate.</summary>
    [Theory]
    [InlineData("tenant-a", false, RequestErrorKind.Forbidden)]
    [InlineData("tenant-b", true, RequestErrorKind.Validation)]
    public async Task ShouldShortCircuitHandlerGivenRejectedAdmission(string tenant, bool hasGrant, RequestErrorKind error)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var app = new ApplicationFixture(portia =>
        {
            _ = portia.Services.AddSingleton<IAccountReadRepository>(new InMemoryAccountRepository(Tenant, null));
            _ = portia.Services.AddSingleton<IAggregateExecutor, UnreachableExecutor>();
            _ = portia.AddAccountsFeature(Tenant, new ConfigurationBuilder().Build());
        });
        var actor = AccountActor(tenant, hasGrant ? AccountId : Uuid.CreateVersion4());
        var request = new OpenAccount(new TenantId(tenant), AccountId);

        // Act
        var result = await app.SendAsync(request, actor, ct);

        // Assert
        Assert.Equal(error, result.Error?.Kind);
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

    /// <summary>A zero-valued transaction leaves its stream empty.</summary>
    [Fact]
    public void ShouldRejectZeroPostingGivenNewTransaction()
    {
        // Arrange
        var actor = new ActorAttribution("account-test-user", "https://accounts.example.test");
        var scenario = new AggregateScenario<Transaction>(new Transaction(Tenant, Uuid.CreateVersion4()));

        // Act
        var result = scenario.WhenCommitOnSuccess(transaction => transaction.Request(AccountId, 0, actor));

        // Assert
        Assert.Equal(RequestErrorKind.Validation, result.Error?.Kind);
        Assert.Empty(scenario.PendingEvents);
    }

    /// <summary>The projector folds account events through its pure reducer into the read repository.</summary>
    [Fact]
    public async Task ShouldProjectReadModelGivenOpeningAndDepositEvents()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var ledger = CreateFixture();
        var actor = AccountActor(AccountId);
        var posting = Uuid.CreateVersion4();
        Assert.True((await ledger.SendAsync(new OpenAccount(Tenant, AccountId), actor, cancellationToken)).IsSuccess);
        Assert.True((await ledger.SendAsync(new DepositFunds(Tenant, AccountId, 125, posting), actor, cancellationToken)).IsSuccess);
        var events = ledger.Services.GetRequiredService<IDomainEventReader>();
        var opened = await events.ReadRecordAsync(new Account(Tenant, AccountId).Stream, 0, cancellationToken);
        var deposited = await events.ReadRecordAsync(BalancePeriod.StreamFor(Tenant, AccountId, 0), 1, cancellationToken);
        var scenario = new ProjectorScenario(Tenant).GivenRecords(opened!, deposited!);
        var accounts = new InMemoryAccountRepository(Tenant, null);
        var projection = AccountsPortiaExtensions.BalanceProjection;
        var identity = projection.BindTenant(Tenant).Checkpoint;

        // Act
        await scenario.RunAsync<AccountProjector>(builder =>
        {
            _ = builder.Services.AddSingleton(accounts);
            _ = builder.Services.AddScoped<IAccountProjectionRepository>(_ => accounts);
            _ = builder.AddEventStreamSource<AccountOpened>(projection.Checkpoint.Pattern)
                .AddEventStreamSource<BalanceSettled>(projection.Checkpoint.Pattern)
                .AddAccountProjection(projection);
        }, cancellationToken);

        // Assert
        var (balance, history) = await accounts.ReadCommittedAsync(AccountId, cancellationToken);
        Assert.Equal(new AccountReadModel(AccountId, 125), balance);
        Assert.Equal(DomainEventPosition.FromRecord(opened!), history?.Opening);
        Assert.Equal(deposited!.Event.Metadata.EventId, history?.Latest.EventId);
        Assert.Equal(deposited.Stream, history?.Latest.Stream);
        Assert.NotEqual(ProjectionCheckpoint.Start, await accounts.LoadCheckpointAsync(identity, cancellationToken));
    }

    /// <summary>The directory handler uses a provider-neutral page and keeps its tenant and role checks.</summary>
    [Fact]
    public async Task ShouldPageBalancesGivenAnAuthorizedSnapshotQuery()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var rows = new[] { new AccountReadModel(AccountId, 125), new AccountReadModel(Uuid.CreateVersion4(), 0) };
        await using var app = CreateFixture(configure: builder =>
        {
            _ = builder.Services.AddScoped<IAccountBalanceDirectory>(_ => new SnapshotDirectory(rows));
            _ = builder.AddAccountBalanceDirectory().AddRequestPipelineBehavior<SnapshotPageLimit>();
        });
        var reader = AccountActor(AccountId);
        ((ClaimsIdentity)reader.Identity!).AddClaim(new Claim(ClaimTypes.Role, AccountBalanceDirectoryAuthorizer.Role));
        var request = new ListAccountBalances(Tenant, new PageRequest(Limit: 1));

        // Act
        var first = await app.SendAsync(request, reader, ct);
        var next = await app.SendAsync(request with { Page = new PageRequest(first.Value.NextCursor, Limit: 2) }, reader, ct);
        var aboveLocalLimit = await app.SendAsync(request with { Page = new PageRequest(Limit: 3) }, reader, ct);
        var denied = await app.SendAsync(request, AccountActor(AccountId), ct);

        // Assert
        Assert.Equal(rows[0], Assert.Single(first.Value.Items));
        Assert.NotNull(first.Value.NextCursor);
        Assert.Equal(rows[1], Assert.Single(next.Value.Items));
        Assert.Null(next.Value.NextCursor);
        Assert.Equal(RequestErrorKind.Validation, aboveLocalLimit.Error?.Kind);
        Assert.Equal(RequestErrorKind.Forbidden, denied.Error?.Kind);
    }

    /// <summary>The application owns the exact bound and checks it after directory authorization.</summary>
    [Fact]
    public async Task ShouldApplyDirectoryPolicyGivenAnExactNegativeThreshold()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateFixture(configure: builder =>
        {
            _ = builder.Services.AddScoped<IAccountBalanceDirectory>(_ => new SnapshotDirectory([]));
            _ = builder.AddAccountBalanceDirectory();
        });
        var reader = AccountActor(AccountId);
        ((ClaimsIdentity)reader.Identity!).AddClaim(new Claim(ClaimTypes.Role, AccountBalanceDirectoryAuthorizer.Role));
        var request = new ListAccountBalances(Tenant, new PageRequest(), new DecimalString(-0.0000000000000000000000000001m));

        // Act
        var invalid = await app.SendAsync(request, reader, ct);
        var denied = await app.SendAsync(request, AccountActor(AccountId), ct);

        // Assert
        Assert.Equal(RequestErrorKind.Validation, invalid.Error?.Kind);
        Assert.Equal("The minimum balance must be zero or greater.", invalid.Error?.Message);
        Assert.Equal(RequestErrorKind.Forbidden, denied.Error?.Kind);
    }

    internal sealed class SnapshotPageLimit : IRequestPipelineBehavior<ListAccountBalances, Page<AccountReadModel>>
    {
        public ValueTask<Result<Page<AccountReadModel>>> HandleAsync(
            IRequestContext<ListAccountBalances> context,
            RequestPipelineNext<Page<AccountReadModel>> continuation,
            CancellationToken ct
        ) => context.Request.Page.Limit <= 2
            ? continuation(ct)
            : ValueTask.FromResult(Result<Page<AccountReadModel>>.Failure(RequestError.Validation("The test snapshot allows at most two items.")));
    }

    sealed class SnapshotDirectory(IReadOnlyList<AccountReadModel> rows) : IAccountBalanceDirectory
    {
        public ValueTask<Result<Page<AccountReadModel>>> ReadPageAsync(
            TenantId tenant,
            PageRequest page,
            DecimalString? minimumBalanceCents,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();
            var minimum = minimumBalanceCents?.Value;
            var matches = rows.Where(row => minimum is null || row.BalanceCents >= minimum).ToArray();
            return ValueTask.FromResult(SnapshotPaging.ReadPage($"{tenant.Value}:test-ledger:balances:{minimumBalanceCents}", matches, page));
        }
    }

    static ApplicationFixture CreateFixture(
        AccountReadModel? readModel = null,
        IConfiguration? configuration = null,
        Action<PortiaBuilder>? configure = null
    ) =>
        new(portia =>
        {
            var accounts = new InMemoryAccountRepository(Tenant, readModel);
            _ = portia.Services.AddSingleton<IAccountReadRepository>(accounts);
            _ = portia.Services.AddSingleton(accounts);
            _ = portia.Services.AddScoped<IAccountProjectionRepository>(_ => accounts);
            _ = portia.AddAccountsFeature(Tenant, configuration ?? new ConfigurationBuilder().Build())
                .AddAccountProjection(new ProjectorIdentity(AccountsPortiaExtensions.BalanceProjection.Name,
                    EventStreamPattern.ForTenant(AccountsPortiaExtensions.StreamArea)))
                .AddTransactionsFeature();
            configure?.Invoke(portia);
        });

    static async Task OpenFundedAsync(ApplicationFixture app, ClaimsPrincipal actor, CancellationToken ct)
    {
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, AccountId), actor, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new DepositFunds(Tenant, AccountId, 500, Uuid.CreateVersion4()), actor, ct)).IsSuccess);
    }

    static async Task<decimal> ReadPostedBalanceAsync(ApplicationFixture app, CancellationToken ct)
    {
        await app.RunUntilIdleAsync([Tenant], ct);
        var result = await app.SendAsync(new GetAccount(Tenant, AccountId), AccountActor(AccountId), ct);
        return result.Value.BalanceCents;
    }

    static ClaimsPrincipal AccountActor(Uuid accountId) => AccountActor(Tenant.Value, accountId);

    static ClaimsPrincipal AccountActor(string tenant, Uuid accountId, string subject = "account-test-user") => new(new ClaimsIdentity(
        [new Claim("account_id", accountId.ToString()),
            new Claim("tenant_id", tenant),
            new Claim("sub", subject, ClaimValueTypes.String, "https://accounts.example.test")],
        "AccountTests"));

    sealed class UnreachableExecutor : IAggregateExecutor
    {
        public ValueTask<Result> ExecuteAsync<TAggregate>(
            TAggregate aggregate,
            Func<TAggregate, AggregateOutcome> operation,
            IExecutionContext context,
            CancellationToken ct = default
        ) where TAggregate : Aggregate => throw new InvalidOperationException("The pipeline must stop before aggregate execution.");

        public ValueTask<Result<TOut>> ExecuteAsync<TAggregate, TOut>(
            TAggregate aggregate,
            Func<TAggregate, AggregateOutcome<TOut>> operation,
            IExecutionContext context,
            CancellationToken ct = default
        ) where TAggregate : Aggregate => throw new InvalidOperationException("The pipeline must stop before aggregate execution.");
    }
}
