using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Acme.Accounts.Quickstart;
using Microsoft.Extensions.DependencyInjection;

namespace Acme.Accounts.Functional.Tests;

/// <summary>Exercises posting and authorization through the Accounts API and worker.</summary>
[Trait("Category", "DockerIntegration")]
public sealed partial class AccountHostTests(PortiaXunitFixture fixture, FitzTestFixture fitz, CassieTestFixture cassie)
    : AccountHostTest(fixture, fitz, cassie)
{
    /// <summary>The Fitz quickstart reports and settles a pending posting through its two executable roles.</summary>
    [Fact]
    public async Task ShouldSettlePendingPostingGivenQuickstartWorkerStarts()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var depositId = Uuid.CreateVersion4();
        var failOnce = 1;
        var apiOptions = new PortiaHostOptions
        {
            Settings = Settings.Settings,
            ConfigureServices = services =>
            {
                var original = services.Last(service => service.ServiceType == typeof(IAggregateWriter));
                _ = services.Remove(original);
                services.AddScoped<IAggregateWriter>(scope => new UnconfirmedDepositWriter(
                    (IAggregateWriter)original.ImplementationFactory!(scope),
                    depositId, () => Interlocked.Exchange(ref failOnce, 0) == 1));
            }
        };
        var workerOptions = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
            {
                ["Accounts:Worker"] = "true"
            }
        };
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsQuickstart>("quickstart-api", apiOptions, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();
        var deposit = new { amount_cents = 500, deposit_id = depositId.ToString() };
        var postingRoute = Route(account) + $"/postings/{depositId}";

        // Act
        using var first = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);
        using var pending = await client.GetAsync(postingRoute, ct);
        using var unprojected = await client.GetAsync(Route(account), ct);
        var reader = api.Services.GetRequiredService<IDomainEventReader>();
        var stream = Transaction.StreamFor(new TenantId(Tenant), depositId);
        await using var worker = await test.StartHostAsync<AccountsQuickstart>("quickstart-worker", workerOptions, ct);
        _ = await PortiaTest.WaitForOutcomeAsync("the quickstart worker to settle the pending posting",
            token => reader.ReadRecordAsync(stream, 1, token), record => record?.Event is TransactionPosted, ct: ct);
        var balance = await WaitForBalanceAsync(client, account, 500, ct);
        using var confirmed = await client.GetAsync(postingRoute, ct);
        using var replay = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        using var problem = JsonDocument.Parse(await first.Content.ReadAsStringAsync(ct));
        Assert.Equal("urn:portia:problem:commit-outcome-unknown", problem.RootElement.GetProperty("type").GetString());
        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
        using var pendingBody = JsonDocument.Parse(await pending.Content.ReadAsStringAsync(ct));
        Assert.Equal((int)PostingState.Pending, pendingBody.RootElement.GetProperty("state").GetInt32());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unprojected.StatusCode);
        Assert.Equal("true", Assert.Single(unprojected.Headers.GetValues(ResultHttpExtensions.TransientHeaderName)));
        Assert.Equal(new AccountReadModel(account, 500), balance);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        using var confirmedBody = JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync(ct));
        Assert.Equal((int)PostingState.Accepted, confirmedBody.RootElement.GetProperty("state").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        await EventAssert.StreamAsync(reader, stream,
            [EventAssert.Expect<TransactionRequested>(),
                EventAssert.Expect<TransactionPosted>(posting => posting.AccountId == account && posting.AmountCents == 500)], ct);
        await EventAssert.StreamAsync(reader, BalancePeriod.StreamFor(new TenantId(Tenant), account, 0),
            [EventAssert.Expect<BalancePeriodOpened>(opening => opening.OpeningBalanceCents == 0),
                EventAssert.Expect<BalanceSettled>(settled =>
                    settled.TransactionId == depositId && settled.AmountCents == 500 && settled.Accepted)], ct);
    }

    /// <summary>Projects an account opened over HTTP before the Worker starts.</summary>
    [Fact]
    public async Task ShouldProjectOpenedAccountGivenWorkerStartsLater()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenAsync(client, account, ct);
        using var before = await client.GetAsync(Route(account), ct);

        // Act
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct);
        var balance = await WaitForBalanceAsync(client, account, 0, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, before.StatusCode);
        Assert.Equal("true", Assert.Single(before.Headers.GetValues(ResultHttpExtensions.TransientHeaderName)));
        Assert.NotNull(balance);
        Assert.Equal(account, balance.AccountId);
        Assert.Equal(0, balance.BalanceCents);
    }

    /// <summary>The posting status route checks tenant and account access before returning a committed posting.</summary>
    [Fact]
    public async Task ShouldAuthorizePostingStatusGivenCommittedDeposit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var otherAccount = Uuid.CreateVersion4();
        var posting = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var owner = AuthenticatedClient(api, account);
        using var other = AuthenticatedClient(api, otherAccount);
        using var opened = await OpenAsync(owner, account, ct);
        using var deposit = await owner.PostAsJsonAsync(Route(account) + "/deposits",
            new { amount_cents = 125, deposit_id = posting.ToString() }, ct);
        var path = Route(account) + $"/postings/{posting}";

        // Act
        using var found = await owner.GetAsync(path, ct);
        using var forbidden = await other.GetAsync(path, ct);
        using var missing = await other.GetAsync(Route(otherAccount) + $"/postings/{posting}", ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.True(deposit.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        using var body = JsonDocument.Parse(await found.Content.ReadAsStringAsync(ct));
        Assert.Equal(125, body.RootElement.GetProperty("amount_cents").GetInt64());
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    /// <summary>The HTTP writer uses the projected period after confirming its opening in Fitz.</summary>
    [Fact]
    public async Task ShouldPersistLedgerRouteGivenProjectedSuccessorPeriod()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var posting = Uuid.CreateVersion4();
        var routing = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
            {
                ["Accounts:UsePostingPeriodHint"] = "true"
            }
        };
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", routing, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();

        for (var i = 0; i <= BalancePeriod.DecisionsPerPeriod; i++)
        {
            using var seed = await DepositAsync(client, account, 1, ct);
            _ = seed.EnsureSuccessStatusCode();
        }

        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct);
        _ = await WaitForBalanceAsync(client, account, BalancePeriod.DecisionsPerPeriod + 1, ct);

        // Act
        using var result = await client.PostAsJsonAsync(Route(account) + "/deposits",
            new { amount_cents = 125, deposit_id = posting.ToString() }, ct);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
        var events = api.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Transaction.StreamFor(new TenantId(Tenant), posting),
            [EventAssert.Expect<TransactionRequested>(intent => intent.StartPeriod == 1),
                EventAssert.Expect<TransactionPosted>(posted => posted.AmountCents == 125)], ct);
    }

    /// <summary>Reports an unknown commit and recognizes the original deposit ID on retry.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldExposeUnknownOutcomeAndCreditOnceGivenDepositRetryAfterCommit(bool workerRecovers)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var depositId = Uuid.CreateVersion4();
        var failOnce = 1;
        var options = new PortiaHostOptions
        {
            Settings = Settings.Settings,
            ConfigureServices = services =>
            {
                var original = services.Last(service => service.ServiceType == typeof(IAggregateWriter));
                _ = services.Remove(original);
                services.AddScoped<IAggregateWriter>(scope => new UnconfirmedDepositWriter(
                    (IAggregateWriter)original.ImplementationFactory!(scope),
                    depositId, () => Interlocked.Exchange(ref failOnce, 0) == 1));
            }
        };
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenFundedAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();
        var deposit = new { amount_cents = 125, deposit_id = depositId.ToString() };
        var reader = api.Services.GetRequiredService<IDomainEventReader>();
        var stream = Transaction.StreamFor(new TenantId(Tenant), depositId);

        // Act
        using var first = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);

        if (workerRecovers)
        {
            await using var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct);
            _ = await PortiaTest.WaitForOutcomeAsync("the posting worker to reconcile the committed intent",
                token => reader.ReadRecordAsync(stream, 1, token), record => record?.Event is TransactionPosted, ct: ct);
        }

        using var replay = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        Assert.False(first.Headers.Contains(ResultHttpExtensions.TransientHeaderName));
        using var problem = JsonDocument.Parse(await first.Content.ReadAsStringAsync(ct));
        Assert.Equal("urn:portia:problem:commit-outcome-unknown", problem.RootElement.GetProperty("type").GetString());
        Assert.DoesNotContain("secret stream address", problem.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        await EventAssert.StreamAsync(reader, stream,
            [EventAssert.Expect<TransactionRequested>(),
                EventAssert.Expect<TransactionPosted>(posting => posting.AccountId == account && posting.AmountCents == 125)], ct);
    }

    /// <summary>Rejects a signed-in principal without a grant for the destination account.</summary>
    [Fact]
    public async Task ShouldDenyOpenGivenGrantForDifferentAccount()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var otherAccount = AuthenticatedClient(api, Uuid.CreateVersion4());

        // Act
        using var denied = await OpenAsync(otherAccount, Uuid.CreateVersion4(), ct);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    sealed class UnconfirmedDepositWriter(IAggregateWriter writer, Uuid depositId, Func<bool> shouldFail) : IAggregateWriter
    {
        public async ValueTask SaveAsync<TAggregate>(TAggregate aggregate, IExecutionContext context, CancellationToken ct)
            where TAggregate : Aggregate
        {
            await writer.SaveAsync(aggregate, context, ct);

            if (context is IRequestContext<DepositFunds> deposit && deposit.Request.RequestId == depositId && shouldFail())
                throw new EventStreamCommitUnknownException("secret stream address", new IOException());
        }
    }
}
