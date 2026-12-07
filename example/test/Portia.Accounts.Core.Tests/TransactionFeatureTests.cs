using System;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Portia.Accounts.Common.Features.Transactions.Commands;
using Portia.Accounts.Common.Features.Transactions.Events;
using Portia.Accounts.Core.Features.Transactions;
using Portia.Accounts.Core.Features.Transactions.Aggregates;

namespace Portia.Accounts.Core.Tests;

/// <summary>Proves posting idempotency and the advisory limit of a projected balance.</summary>
public sealed class TransactionFeatureTests
{
    static readonly TenantId Tenant = new("transaction-tenant");

    /// <summary>A committed retry can confirm its terms from one validated history.</summary>
    [Fact]
    public async Task ShouldReplayCommittedDepositGivenOneHistoryRead()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var request = new DepositFunds(Tenant, account, 125, Uuid.CreateVersion4());
        var stream = Transaction.StreamFor(Tenant, request.RequestId);
        var reads = 0;
        await using var app = CreateApplication(new AdvisoryBalance(), portia =>
        {
            var original = portia.Services.Last(service => service.ServiceType == typeof(IAggregateReader));
            _ = portia.Services.Remove(original);
            _ = portia.Services.AddScoped<IAggregateReader>(scope => new CountingReader(
                (IAggregateReader)original.ImplementationFactory!(scope), stream, () => reads++));
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(request, RequestActor.System, ct)).IsSuccess);
        reads = 0;

        // Act
        var result = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(1, reads);
        Assert.Equal(125, (await ReadPostingAsync(app, request.RequestId, ct)).AmountCents);
    }

    /// <summary>A new request rechecks its transaction after admission and can confirm a competing commit.</summary>
    [Fact]
    public async Task ShouldConfirmPostingGivenSameWithdrawalCommitsDuringDeniedAdmission()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var request = new WithdrawFunds(Tenant, account, Uuid.CreateVersion4(), 125);
        var balance = new AdvisoryBalance();
        await using var app = CreateApplication(balance);
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);
        balance.Read = async token =>
        {
            if (balance.Reads == 1)
            {
                Assert.True((await app.SendAsync(request, RequestActor.System, token)).IsSuccess);
                return Observation(0);
            }

            return Observation(500);
        };

        // Act
        var result = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(2, balance.Reads);
        Assert.Equal(-125, (await ReadPostingAsync(app, request.RequestId, ct)).AmountCents);

        ProjectionObservation<AccountReadModel?> Observation(long cents) => new(new AccountReadModel(account, cents),
            new ProjectionFreshness(ProjectionFreshnessStatus.CaughtUp, 0, 0, null));
    }

    /// <summary>Competing debits can both pass advisory checks and produce a signed balance.</summary>
    [Fact]
    public async Task ShouldProjectOverdraftGivenTwoDebitsPassTheSameAdvisoryCheck()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var credit = new DepositFunds(Tenant, account, 500, Uuid.CreateVersion4());
        var first = new WithdrawFunds(Tenant, account, Uuid.CreateVersion4(), 425);
        var second = new WithdrawFunds(Tenant, account, Uuid.CreateVersion4(), 125);
        var balance = new AdvisoryBalance();
        await using var app = CreateApplication(balance);
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(credit, RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([Tenant], ct);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var posting = Assert.IsType<DomainEventRecord>(await events.ReadRecordAsync(Transaction.StreamFor(Tenant, credit.RequestId), 0, ct));
        var identity = new CheckpointIdentity(AccountsPortiaExtensions.ProjectorName,
            EventStreamPattern.ForPattern(Tenant.Value, AccountsPortiaExtensions.StreamArea));
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(identity.Pattern, ct));
        var observer = app.Services.GetRequiredService<ProjectionFreshnessObserver>();
        balance.Read = async token =>
        {
            var model = (await app.SendAsync(new GetAccount(Tenant, account), RequestActor.System, token)).Value;
            var snapshot = new ProjectionSnapshot<AccountReadModel?>(model, identity, checkpoint, DomainEventPosition.FromRecord(posting));
            var observation = await observer.ObserveAsync<AccountReadModel?>(snapshot, token);
            Assert.Equal(ProjectionFreshnessStatus.CaughtUp, observation.Value.Freshness.Status);

            if (balance.Reads == 1)
                Assert.True((await app.SendAsync(first, RequestActor.System, token)).IsSuccess);

            return observation;
        };

        // Act
        var posted = await app.SendAsync(second, RequestActor.System, ct);
        var replay = await app.SendAsync(second, RequestActor.System, ct);
        await app.RunUntilIdleAsync([Tenant], ct);

        // Assert
        Assert.True(posted.IsSuccess);
        Assert.True(replay.IsSuccess);
        Assert.Equal(2, balance.Reads);
        var projected = await app.SendAsync(new GetAccount(Tenant, account), RequestActor.System, ct);
        Assert.Equal(-50, projected.Value.BalanceCents);
        Assert.Equal(-425, (await ReadPostingAsync(app, first.RequestId, ct)).AmountCents);
        Assert.Equal(-125, (await ReadPostingAsync(app, second.RequestId, ct)).AmountCents);
    }

    /// <summary>An unconfirmed projection leaves the transaction stream empty.</summary>
    [Theory]
    [InlineData(ProjectionFreshnessStatus.Behind)]
    [InlineData(ProjectionFreshnessStatus.Unknown)]
    public async Task ShouldDeferNewDebitGivenUnconfirmedProjection(ProjectionFreshnessStatus status)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var withdrawal = Uuid.CreateVersion4();
        await using var app = CreateApplication(new AdvisoryBalance
        {
            Read = _ => ValueTask.FromResult<Result<ProjectionObservation<AccountReadModel?>>>(
                new ProjectionObservation<AccountReadModel?>(new AccountReadModel(account, 500), new ProjectionFreshness(status, null, null, null)))
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);

        // Act
        var result = await app.SendAsync(new WithdrawFunds(Tenant, account, withdrawal, 125), RequestActor.System, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind);
        Assert.Equal("The balance projection could not be confirmed as caught up.", result.Error?.Message);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        Assert.Null(await events.ReadRecordAsync(Transaction.StreamFor(Tenant, withdrawal), 0, ct));
    }

    /// <summary>A caught-up balance can discourage a debit when the shortfall is already visible.</summary>
    [Fact]
    public async Task ShouldDeclineDebitGivenAdvisoryShortfall()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var withdrawal = Uuid.CreateVersion4();
        await using var app = CreateApplication(new AdvisoryBalance
        {
            Read = _ => ValueTask.FromResult<Result<ProjectionObservation<AccountReadModel?>>>(
                new ProjectionObservation<AccountReadModel?>(new AccountReadModel(account, 50),
                    new ProjectionFreshness(ProjectionFreshnessStatus.CaughtUp, 0, 0, null)))
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);

        // Act
        var result = await app.SendAsync(new WithdrawFunds(Tenant, account, withdrawal, 125), RequestActor.System, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Conflict, result.Error?.Kind);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        Assert.Null(await events.ReadRecordAsync(Transaction.StreamFor(Tenant, withdrawal), 0, ct));
    }

    /// <summary>A debit with a lost acknowledgment can be retried without applying the posting twice.</summary>
    [Fact]
    public async Task ShouldConfirmOneDebitGivenCommitAcknowledgmentIsLost()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var withdrawal = Uuid.CreateVersion4();
        var interrupt = 1;
        var balance = new AdvisoryBalance
        {
            Read = _ => ValueTask.FromResult<Result<ProjectionObservation<AccountReadModel?>>>(
                new ProjectionObservation<AccountReadModel?>(new AccountReadModel(account, 500),
                    new ProjectionFreshness(ProjectionFreshnessStatus.CaughtUp, 0, 0, null)))
        };
        await using var app = CreateApplication(balance, portia =>
        {
            var original = portia.Services.Last(service => service.ServiceType == typeof(IAggregateWriter));
            _ = portia.Services.Remove(original);
            _ = portia.Services.AddScoped<IAggregateWriter>(scope => new InterruptDebitWriter(
                (IAggregateWriter)original.ImplementationFactory!(scope), () => Interlocked.Exchange(ref interrupt, 0) == 1));
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new DepositFunds(Tenant, account, 500, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);
        var request = new WithdrawFunds(Tenant, account, withdrawal, 125);

        // Act
        var unknown = await Record.ExceptionAsync(async () => await app.SendAsync(request, RequestActor.System, ct));
        var replay = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        _ = Assert.IsType<EventStreamCommitUnknownException>(unknown);
        Assert.True(replay.IsSuccess);
        Assert.Equal(1, balance.Reads);
        Assert.Equal(-125, (await ReadPostingAsync(app, withdrawal, ct)).AmountCents);
    }

    static ApplicationFixture CreateApplication(AdvisoryBalance balance, Action<PortiaBuilder>? configure = null) => new(portia =>
    {
        var repository = new InMemoryAccountRepository(Tenant, null);
        _ = portia.Services.AddSingleton(repository);
        _ = portia.Services.AddSingleton<IAccountReadRepository>(balance);
        _ = portia.AddAccountsFeature(Tenant, new ConfigurationBuilder().Build())
            .AddAccountProjection<InMemoryAccountRepository>(AccountsPortiaExtensions.BalanceProjection())
            .AddTransactionsFeature();
        configure?.Invoke(portia);
    });

    static async ValueTask<TransactionPosted> ReadPostingAsync(ApplicationFixture app, Uuid id, CancellationToken ct)
    {
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var stream = Transaction.StreamFor(Tenant, id);
        var posting = Assert.IsType<TransactionPosted>((await events.ReadRecordAsync(stream, 0, ct))?.Event);
        Assert.Null(await events.ReadRecordAsync(stream, 1, ct));
        return posting;
    }

    sealed class AdvisoryBalance : IAccountReadRepository
    {
        internal Func<CancellationToken, ValueTask<Result<ProjectionObservation<AccountReadModel?>>>> Read { get; set; } =
            _ => throw new InvalidOperationException("The test did not supply a balance observation.");

        internal int Reads { get; private set; }

        public ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
            throw new InvalidOperationException("This test only provides a read with freshness.");

        public ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ReadWithFreshnessAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
        {
            Reads++;
            return Read(ct);
        }
    }

    sealed class InterruptDebitWriter(IAggregateWriter writer, Func<bool> interrupt) : IAggregateWriter
    {
        public async ValueTask SaveAsync<TAggregate>(TAggregate aggregate, IExecutionContext context, CancellationToken ct)
            where TAggregate : Aggregate
        {
            await writer.SaveAsync(aggregate, context, ct);

            if (context is IRequestContext<WithdrawFunds> && interrupt())
                throw new EventStreamCommitUnknownException("The debit acknowledgment was lost.", new InvalidOperationException());
        }
    }

    sealed class CountingReader(IAggregateReader inner, EventStreamAddress stream, Action seen) : IAggregateReader
    {
        public ValueTask<TAggregate> HydrateAsync<TAggregate>(TAggregate aggregate, CancellationToken ct = default)
            where TAggregate : Aggregate
        {
            if (aggregate.Stream == stream)
                seen();

            return inner.HydrateAsync(aggregate, ct);
        }
    }
}
