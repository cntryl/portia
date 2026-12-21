using System;
using System.Linq;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Common.Features.Transactions.Queries;
using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Acme.Accounts.Core.Features.Transactions.Ports;
using Microsoft.Extensions.Configuration;

namespace Acme.Accounts.Core.Tests;

/// <summary>Proves posting idempotency and the advisory limit of a projected balance.</summary>
public sealed class TransactionFeatureTests
{
    static readonly TenantId Tenant = new("transaction-tenant");
    static readonly CheckpointIdentity BalanceProjection = new(AccountsPortiaExtensions.ProjectorName,
        EventStreamPattern.ForTenant(AccountsPortiaExtensions.StreamArea));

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
        await AssertPostingAsync(app, request.RequestId, 125, ct);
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
        Assert.True((await app.SendAsync(new DepositFunds(Tenant, account, 500, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);
        balance.Read = async token =>
        {
            if (balance.Reads == 1)
            {
                Assert.True((await app.SendAsync(request, RequestActor.System, token)).IsSuccess);
                return new AccountReadModel(account, 0);
            }

            return new AccountReadModel(account, 500);
        };

        // Act
        var result = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(2, balance.Reads);
        await AssertPostingAsync(app, request.RequestId, -125, ct);
    }

    /// <summary>The balance owner refuses a competing debit after both pass the same advisory check.</summary>
    [Fact]
    public async Task ShouldRefuseOneDebitGivenTwoDebitsPassTheSameAdvisoryCheck()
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
        var posting = Assert.IsType<DomainEventRecord>(await events.ReadRecordAsync(Transaction.StreamFor(Tenant, credit.RequestId), 1, ct));
        var checkpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(BalanceProjection.BindTenant(Tenant).Pattern, ct));
        var observer = app.Services.GetRequiredService<ProjectionFreshnessObserver>();
        balance.Read = async token =>
        {
            var model = (await app.SendAsync(new GetAccount(Tenant, account), RequestActor.System, token)).Value;
            var result = await observer.ReadCaughtUpAsync<AccountReadModel>(BalanceProjection, Tenant,
                (identity, _) => ValueTask.FromResult<Result<ProjectionSnapshot<AccountReadModel>>>(
                    new ProjectionSnapshot<AccountReadModel>(model, identity, checkpoint, DomainEventPosition.FromRecord(posting))), token);
            Assert.True(result.IsSuccess);

            if (balance.Reads == 1)
                Assert.True((await app.SendAsync(first, RequestActor.System, token)).IsSuccess);

            return result;
        };

        // Act
        var posted = await app.SendAsync(second, RequestActor.System, ct);
        var replay = await app.SendAsync(second, RequestActor.System, ct);
        var collision = await app.SendAsync(second with { AmountCents = 100 }, RequestActor.System, ct);
        await app.RunUntilIdleAsync([Tenant], ct);

        // Assert
        Assert.Equal(RequestErrorKind.Conflict, posted.Error?.Kind);
        Assert.Equal(posted.Error?.Kind, replay.Error?.Kind);
        Assert.Equal(posted.Error?.Message, replay.Error?.Message);
        Assert.Equal(RequestErrorKind.Conflict, collision.Error?.Kind);
        Assert.NotEqual(replay.Error?.Message, collision.Error?.Message);
        Assert.Equal(2, balance.Reads);
        var projected = await app.SendAsync(new GetAccount(Tenant, account), RequestActor.System, ct);
        Assert.Equal(75, projected.Value.BalanceCents);
        await AssertPostingAsync(app, first.RequestId, -425, ct);
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, second.RequestId),
            [EventAssert.Expect<TransactionRequested>(intent => intent.AmountCents == -125),
                EventAssert.Expect<TransactionRefused>(refusal => refusal.AmountCents == -125)], ct);
        await EventAssert.StreamAsync(events, BalancePeriod.StreamFor(Tenant, account, 0),
            [EventAssert.Expect<BalancePeriodOpened>(opened => opened.OpeningBalanceCents == 0),
                EventAssert.Expect<BalanceSettled>(decision => decision.TransactionId == credit.RequestId && decision.Accepted),
                EventAssert.Expect<BalanceSettled>(decision => decision.TransactionId == first.RequestId && decision.Accepted),
                EventAssert.Expect<BalanceSettled>(decision => decision.TransactionId == second.RequestId && !decision.Accepted)], ct);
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
        var balance = new AdvisoryBalance();
        await using var app = CreateApplication(balance);
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var observer = new ProjectionFreshnessObserver(status == ProjectionFreshnessStatus.Behind ? events : null);
        balance.Read = token => observer.ReadCaughtUpAsync<AccountReadModel>(BalanceProjection, Tenant,
            (identity, _) => ValueTask.FromResult<Result<ProjectionSnapshot<AccountReadModel>>>(
                new ProjectionSnapshot<AccountReadModel>(new AccountReadModel(account, 500), identity, ProjectionCheckpoint.Start, null)),
            token);

        // Act
        var result = await app.SendAsync(new WithdrawFunds(Tenant, account, withdrawal, 125), RequestActor.System, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind);
        Assert.True(result.Error?.IsTransient);
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, withdrawal), [], ct);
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
            Read = _ => ValueTask.FromResult<Result<AccountReadModel>>(new AccountReadModel(account, 50))
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);

        // Act
        var result = await app.SendAsync(new WithdrawFunds(Tenant, account, withdrawal, 125), RequestActor.System, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Conflict, result.Error?.Kind);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, withdrawal), [], ct);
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
            Read = _ => ValueTask.FromResult<Result<AccountReadModel>>(new AccountReadModel(account, 500))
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
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var pending = new List<DomainEvent>();

        await foreach (var record in events.ReadAsync(Transaction.StreamFor(Tenant, withdrawal), 0, ct))
            pending.Add(record.Event);

        var replay = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        _ = Assert.IsType<EventStreamCommitUnknownException>(unknown);
        _ = Assert.IsType<TransactionRequested>(Assert.Single(pending));
        Assert.True(replay.IsSuccess);
        Assert.Equal(1, balance.Reads);
        await AssertPostingAsync(app, withdrawal, -125, ct);
        await EventAssert.StreamAsync(events, BalancePeriod.StreamFor(Tenant, account, 0),
            [EventAssert.Expect<BalancePeriodOpened>(), EventAssert.Expect<BalanceSettled>(),
                EventAssert.Expect<BalanceSettled>(decision => decision.TransactionId == withdrawal && decision.Accepted)], ct);
    }

    /// <summary>The Accounts worker settles a pending posting after its caller loses the response.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task ShouldReconcilePostingGivenLostResponse(bool commitBeforeLoss, bool accepted, bool callerRetries)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var request = new WithdrawFunds(Tenant, account, Uuid.CreateVersion4(), 125);
        var status = new GetPostingStatus(Tenant, account, request.RequestId);
        var interrupt = 1;
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var balance = new AdvisoryBalance
        {
            Read = _ => ValueTask.FromResult<Result<AccountReadModel>>(new AccountReadModel(account, 500))
        };
        await using var app = CreateApplication(balance, portia =>
        {
            var original = portia.Services.Last(service => service.ServiceType == typeof(IAggregateWriter));
            _ = portia.Services.Remove(original);
            _ = portia.Services.AddScoped<IAggregateWriter>(scope => new InterruptDebitWriter(
                (IAggregateWriter)original.ImplementationFactory!(scope),
                () => Interlocked.Exchange(ref interrupt, 0) == 1, commitBeforeLoss, async token =>
                {
                    writing.TrySetResult();
                    await release.Task.WaitAsync(token);
                }));
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);


        if (accepted)
            Assert.True((await app.SendAsync(new DepositFunds(Tenant, account, 500, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);


        var response = await Record.ExceptionAsync(async () => await app.SendAsync(request, RequestActor.System, ct));
        var pending = await app.SendAsync(status, RequestActor.System, ct);

        // Act
        var retry = callerRetries ? app.SendAsync(request, RequestActor.System, ct).AsTask() : null;

        try
        {
            if (retry is not null)
                await writing.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            await app.RunUntilIdleAsync([Tenant], ct);
        }
        finally
        {
            release.TrySetResult();
        }

        var caller = retry is null ? (Result?)null : await retry;

        // Assert
        Assert.IsType<EventStreamCommitUnknownException>(response);
        Assert.Equal(new PostingStatus(-125, PostingState.Pending), pending.Value);

        if (caller is { } confirmation)
        {
            Assert.Equal(accepted, confirmation.IsSuccess);

            if (!accepted)
                Assert.Equal(RequestErrorKind.Conflict, confirmation.Error?.Kind);
        }

        var settled = await app.SendAsync(status, RequestActor.System, ct);
        Assert.Equal(new PostingStatus(-125, accepted ? PostingState.Accepted : PostingState.Refused), settled.Value);
        var other = await app.SendAsync(status with { AccountId = Uuid.CreateVersion4() }, RequestActor.System, ct);
        Assert.Equal(RequestErrorKind.NotFound, other.Error?.Kind);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, request.RequestId),
            [EventAssert.Expect<TransactionRequested>(),
                accepted ? EventAssert.Expect<TransactionPosted>() : EventAssert.Expect<TransactionRefused>()], ct);
        var settlement = EventAssert.Expect<BalanceSettled>(decision =>
            decision.TransactionId == request.RequestId && decision.Accepted == accepted);
        await EventAssert.StreamAsync(events, BalancePeriod.StreamFor(Tenant, account, 0), accepted
            ? [EventAssert.Expect<BalancePeriodOpened>(), EventAssert.Expect<BalanceSettled>(), settlement]
            : [EventAssert.Expect<BalancePeriodOpened>(), settlement], ct);
    }

    /// <summary>Status requires an outcome recorded by the same posting owner.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportUnconfirmedStatusGivenFactWithDifferentTransactionIdentity(bool legacy)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var transaction = Uuid.CreateVersion4();
        var other = Uuid.CreateVersion4();
        await using var app = CreateApplication(new AdvisoryBalance());
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);
        var store = app.Services.GetRequiredService<IEventStore>();
        var stream = Transaction.StreamFor(Tenant, transaction);


        if (!legacy)
            await store.AppendAsync(stream, 0, [DomainEventSeed.Attach(new TransactionRequested(account, 125), transaction, 1)], ct);

        var version = legacy ? 1UL : 2UL;
        await store.AppendAsync(stream, version - 1, [DomainEventSeed.Attach(new TransactionPosted(account, 125), other, version)], ct);

        // Act
        var status = await app.SendAsync(new GetPostingStatus(Tenant, account, transaction), RequestActor.System, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, status.Error?.Kind);
    }

    /// <summary>A temporarily unavailable advisory hint cannot prevent authoritative settlement.</summary>
    [Fact]
    public async Task ShouldSettleFromStartGivenAdvisoryHintTimesOut()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var request = new DepositFunds(Tenant, account, 125, Uuid.CreateVersion4());
        var hint = new PostingPeriodHint { Failure = new TimeoutException("The hint lookup timed out.") };
        await using var app = CreateApplication(new AdvisoryBalance(), portia =>
            portia.Services.AddSingleton<IPostingPeriodHint>(hint));
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);

        // Act
        var result = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        Assert.True(result.IsSuccess);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, request.RequestId),
            [EventAssert.Expect<TransactionRequested>(intent => intent.StartPeriod == 0),
                EventAssert.Expect<TransactionPosted>(posted => posted.AmountCents == 125)], ct);
    }

    /// <summary>A proven hint bounds ledger reads by the rollout lag while an unproven hint falls back.</summary>
    [Theory]
    [InlineData(null, 0, 9)]
    [InlineData(5L, 5, 4)]
    [InlineData(8L, 8, 1)]
    [InlineData(12L, 0, 9)]
    public async Task ShouldBoundLedgerReadsGivenAdvisoryPeriod(long? candidate, int start, int expectedReads)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var hint = new PostingPeriodHint();
        var reads = 0;
        await using var app = CreateApplication(new AdvisoryBalance(), portia =>
        {
            _ = portia.Services.AddSingleton<IPostingPeriodHint>(hint);
            var original = portia.Services.Last(service => service.ServiceType == typeof(IAggregateReader));
            _ = portia.Services.Remove(original);
            _ = portia.Services.AddScoped<IAggregateReader>(scope => new CountingReader(
                (IAggregateReader)original.ImplementationFactory!(scope),
                stream => stream.Resource.StartsWith($"balance-{account}-", StringComparison.Ordinal),
                () => reads++));
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);


        for (var i = 0; i <= 8 * BalancePeriod.DecisionsPerPeriod; i++)
            Assert.True((await app.SendAsync(new DepositFunds(Tenant, account, 1, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);

        reads = 0;
        hint.Period = candidate;
        var request = new DepositFunds(Tenant, account, 125, Uuid.CreateVersion4());

        // Act
        var posted = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        Assert.True(posted.IsSuccess);
        Assert.Equal(expectedReads, reads);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var intent = await events.ReadRecordAsync(Transaction.StreamFor(Tenant, request.RequestId), 0, ct);
        Assert.Equal(start, Assert.IsType<TransactionRequested>(intent?.Event).StartPeriod);
    }

    /// <summary>A newer hint cannot reroute an unresolved posting after its original period seals.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRetainOriginalRoutingGivenLostResponseAndPeriodRollover(bool workerRecovers)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var hint = new PostingPeriodHint();
        var interrupt = 1;
        var balance = new AdvisoryBalance
        {
            Read = _ => ValueTask.FromResult<Result<AccountReadModel>>(new AccountReadModel(account, 500))
        };
        await using var app = CreateApplication(balance, portia =>
        {
            _ = portia.Services.AddSingleton<IPostingPeriodHint>(hint);
            var original = portia.Services.Last(service => service.ServiceType == typeof(IAggregateWriter));
            _ = portia.Services.Remove(original);
            _ = portia.Services.AddScoped<IAggregateWriter>(scope => new InterruptDebitWriter(
                (IAggregateWriter)original.ImplementationFactory!(scope), () => Interlocked.Exchange(ref interrupt, 0) == 1));
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);

        for (var i = 1; i < 2 * BalancePeriod.DecisionsPerPeriod; i++)
            Assert.True((await app.SendAsync(new DepositFunds(Tenant, account, 10, Uuid.CreateVersion4()), RequestActor.System, ct)).IsSuccess);

        hint.Period = 1;
        var request = new WithdrawFunds(Tenant, account, Uuid.CreateVersion4(), 125);
        var lost = await Record.ExceptionAsync(async () => await app.SendAsync(request, RequestActor.System, ct));
        var successor = new DepositFunds(Tenant, account, 10, Uuid.CreateVersion4());
        Assert.True((await app.SendAsync(successor, RequestActor.System, ct)).IsSuccess);
        hint.Period = 2;

        // Act
        if (workerRecovers)
            await app.RunUntilIdleAsync([Tenant], ct);

        var replay = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        Assert.IsType<EventStreamCommitUnknownException>(lost);
        Assert.True(replay.IsSuccess);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Transaction.StreamFor(Tenant, request.RequestId),
            [EventAssert.Expect<TransactionRequested>(intent => intent.StartPeriod == 1),
                EventAssert.Expect<TransactionPosted>(posting => posting.AmountCents == -125)], ct);
        await EventAssert.StreamAsync(events, BalancePeriod.StreamFor(Tenant, account, 2),
            [EventAssert.Expect<BalancePeriodOpened>(),
                EventAssert.Expect<BalanceSettled>(decision => decision.TransactionId == successor.RequestId)], ct);
    }

    /// <summary>Recovery preserves an unresolved posting when its pinned period is absent.</summary>
    [Fact]
    public async Task ShouldKeepPostingPendingGivenMissingOriginalPeriod()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var transaction = Uuid.CreateVersion4();
        await using var app = CreateApplication(new AdvisoryBalance());
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);
        var store = app.Services.GetRequiredService<IEventStore>();
        var stream = Transaction.StreamFor(Tenant, transaction);
        var intent = new TransactionRequested(account, 100) { StartPeriod = 1 };
        await store.AppendAsync(stream, 0, [DomainEventSeed.Attach(intent, transaction, 1)], ct);

        // Act
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([Tenant], ct).AsTask());

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, Assert.IsType<ProcessorFailureException>(error).Error?.Kind);
        await EventAssert.StreamAsync(store, stream, [EventAssert.Expect<TransactionRequested>(request => request.StartPeriod == 1)], ct);
        await EventAssert.StreamAsync(store, BalancePeriod.StreamFor(Tenant, account, 1), [], ct);
    }

    /// <summary>Distinct refusals close a statement period and exact retries never cross into its successor.</summary>
    [Fact]
    public async Task ShouldCarryBalanceGivenLostRefusalAtPeriodClose()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var interrupt = 0;
        var balance = new AdvisoryBalance
        {
            Read = _ => ValueTask.FromResult<Result<AccountReadModel>>(new AccountReadModel(account, 500))
        };
        await using var app = CreateApplication(balance, portia =>
        {
            var original = portia.Services.Last(service => service.ServiceType == typeof(IAggregateWriter));
            _ = portia.Services.Remove(original);
            _ = portia.Services.AddScoped<IAggregateWriter>(scope => new InterruptDebitWriter(
                (IAggregateWriter)original.ImplementationFactory!(scope), () => Interlocked.Exchange(ref interrupt, 0) == 1));
        });
        Assert.True((await app.SendAsync(new OpenAccount(Tenant, account), RequestActor.System, ct)).IsSuccess);
        var funding = new DepositFunds(Tenant, account, 100, Uuid.CreateVersion4());
        Assert.True((await app.SendAsync(funding, RequestActor.System, ct)).IsSuccess);
        var refused = Enumerable.Range(1, BalancePeriod.DecisionsPerPeriod - 1)
            .Select(_ => new WithdrawFunds(Tenant, account, Uuid.CreateVersion4(), 200)).ToArray();

        foreach (var withdrawal in refused[..^1])
            Assert.Equal(RequestErrorKind.Conflict, (await app.SendAsync(withdrawal, RequestActor.System, ct)).Error?.Kind);

        var finalRefusal = refused[^1];
        var next = new WithdrawFunds(Tenant, account, Uuid.CreateVersion4(), 100);
        var events = app.Services.GetRequiredService<IDomainEventReader>();
        var unresolved = Transaction.StreamFor(Tenant, finalRefusal.RequestId);
        interrupt = 1;

        // Act
        var unknown = await Record.ExceptionAsync(async () => await app.SendAsync(finalRefusal, RequestActor.System, ct));
        var stillPending = await events.ReadRecordAsync(unresolved, 1, ct);
        var accepted = await app.SendAsync(next, RequestActor.System, ct);
        var retry = await app.SendAsync(finalRefusal, RequestActor.System, ct);

        // Assert
        _ = Assert.IsType<EventStreamCommitUnknownException>(unknown);
        Assert.Null(stillPending);
        Assert.True(accepted.IsSuccess);
        Assert.Equal(RequestErrorKind.Conflict, retry.Error?.Kind);
        EventExpectation[] firstPeriod =
        [
            EventAssert.Expect<BalancePeriodOpened>(opened => opened.OpeningBalanceCents == 0),
            EventAssert.Expect<BalanceSettled>(decision => decision.TransactionId == funding.RequestId && decision.Accepted),
            .. refused.Select(withdrawal => EventAssert.Expect<BalanceSettled>(decision =>
                decision.TransactionId == withdrawal.RequestId && !decision.Accepted))
        ];
        await EventAssert.StreamAsync(events, BalancePeriod.StreamFor(Tenant, account, 0), firstPeriod, ct);
        await EventAssert.StreamAsync(events, BalancePeriod.StreamFor(Tenant, account, 1),
            [EventAssert.Expect<BalancePeriodOpened>(opened => opened.OpeningBalanceCents == 100),
                EventAssert.Expect<BalanceSettled>(decision => decision.TransactionId == next.RequestId && decision.Accepted)], ct);
        await EventAssert.StreamAsync(events, unresolved,
            [EventAssert.Expect<TransactionRequested>(), EventAssert.Expect<TransactionRefused>()], ct);
        await AssertPostingAsync(app, next.RequestId, -100, ct);
    }

    /// <summary>Existing posted history seeds the new owner once and remains replayable.</summary>
    [Fact]
    public async Task ShouldCarryCommittedLegacyFundsGivenFirstAuthoritativeWithdrawal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var prior = Uuid.CreateVersion4();
        var request = new WithdrawFunds(Tenant, account, Uuid.CreateVersion4(), 60);
        var balance = new AdvisoryBalance
        {
            Read = _ => ValueTask.FromResult<Result<AccountReadModel>>(new AccountReadModel(account, 100))
        };
        await using var app = CreateApplication(balance);
        var store = app.Services.GetRequiredService<IEventStore>();
        var owner = new ActorAttribution("legacy-owner", "https://accounts.example.test");
        await store.AppendAsync(Account.StreamFor(Tenant, account), 0,
            [DomainEventSeed.Attach(new AccountOpened(owner), account, 1)], ct);
        await store.AppendAsync(Transaction.StreamFor(Tenant, prior), 0,
            [DomainEventSeed.Attach(new TransactionPosted(account, 100), prior, 1)], ct);

        // Act
        var accepted = await app.SendAsync(request, RequestActor.System, ct);
        var refused = await app.SendAsync(request with { RequestId = Uuid.CreateVersion4() }, RequestActor.System, ct);
        await app.RunUntilIdleAsync([Tenant], ct);

        // Assert
        Assert.True(accepted.IsSuccess);
        Assert.Equal(RequestErrorKind.Conflict, refused.Error?.Kind);
        var projected = await app.SendAsync(new GetAccount(Tenant, account), RequestActor.System, ct);
        Assert.Equal(40, projected.Value.BalanceCents);
        await EventAssert.StreamAsync(store, BalancePeriod.StreamFor(Tenant, account, 0),
            [EventAssert.Expect<BalancePeriodOpened>(opened => opened.OpeningBalanceCents == 100),
                EventAssert.Expect<BalanceSettled>(decision => decision.Accepted),
                EventAssert.Expect<BalanceSettled>(decision => !decision.Accepted)], ct);
    }

    static ApplicationFixture CreateApplication(AdvisoryBalance balance, Action<PortiaBuilder>? configure = null) => new(portia =>
    {
        var repository = new InMemoryAccountRepository(Tenant, null, balance.ReadCaughtUpAsync);
        _ = portia.Services.AddScoped<IAccountProjectionRepository>(_ => repository);
        _ = portia.Services.AddSingleton<IAccountReadRepository>(repository);
        _ = portia.AddAccountsFeature(Tenant, new ConfigurationBuilder().Build())
            .AddAccountProjection(BalanceProjection)
            .AddTransactionsFeature();
        configure?.Invoke(portia);
    });

    static ValueTask AssertPostingAsync(ApplicationFixture app, Uuid id, long amount, CancellationToken ct) =>
        EventAssert.StreamAsync(app.Services.GetRequiredService<IDomainEventReader>(), Transaction.StreamFor(Tenant, id),
            [EventAssert.Expect<TransactionRequested>(intent => intent.AmountCents == amount),
                EventAssert.Expect<TransactionPosted>(posting => posting.AmountCents == amount)], ct);

    sealed class AdvisoryBalance
    {
        internal Func<CancellationToken, ValueTask<Result<AccountReadModel>>> Read { get; set; } =
            _ => throw new InvalidOperationException("The test did not supply a caught-up balance.");

        internal int Reads { get; private set; }

        internal ValueTask<Result<AccountReadModel>> ReadCaughtUpAsync(CancellationToken ct)
        {
            Reads++;
            return Read(ct);
        }
    }

    sealed class InterruptDebitWriter(
        IAggregateWriter writer,
        Func<bool> interrupt,
        bool commitBeforeLoss = true,
        Func<CancellationToken, ValueTask>? beforeRetry = null
    ) : IAggregateWriter
    {
        public async ValueTask SaveAsync<TAggregate>(TAggregate aggregate, IExecutionContext context, CancellationToken ct)
            where TAggregate : Aggregate
        {
            var isDebit = aggregate is BalancePeriod && context is IRequestContext<WithdrawFunds>;
            var loseResponse = isDebit && interrupt();

            if (isDebit && !loseResponse && beforeRetry is not null)
                await beforeRetry(ct);

            if (!loseResponse || commitBeforeLoss)
                await writer.SaveAsync(aggregate, context, ct);

            if (loseResponse)
                throw new EventStreamCommitUnknownException("The debit acknowledgment was lost.", new InvalidOperationException());
        }
    }

    sealed class PostingPeriodHint : IPostingPeriodHint
    {
        internal long? Period { get; set; }
        internal Exception? Failure { get; init; }

        public ValueTask<long?> ReadAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
            Failure is { } failure ? ValueTask.FromException<long?>(failure) : ValueTask.FromResult(Period);
    }

    sealed class CountingReader(IAggregateReader inner, Func<EventStreamAddress, bool> matches, Action seen) : IAggregateReader
    {
        internal CountingReader(IAggregateReader inner, EventStreamAddress stream, Action seen)
            : this(inner, candidate => candidate == stream, seen)
        {
        }

        public ValueTask<TAggregate> HydrateAsync<TAggregate>(TAggregate aggregate, CancellationToken ct = default)
            where TAggregate : Aggregate
        {
            if (matches(aggregate.Stream))
                seen();

            return inner.HydrateAsync(aggregate, ct);
        }
    }
}
