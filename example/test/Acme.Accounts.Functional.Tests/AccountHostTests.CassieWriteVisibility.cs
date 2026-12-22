using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Acme.Accounts.Adapters.Cassie.Features.Accounts.Repositories;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Core.Features.Accounts.Models;
using Acme.Accounts.Core.Features.Accounts.Projectors;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Microsoft.Extensions.DependencyInjection;

namespace Acme.Accounts.Functional.Tests;

public sealed partial class AccountHostTests
{
    /// <summary>Confirms a particular committed posting through the Cassie balance row in the selected generation.</summary>
    [Fact]
    public async Task ShouldConfirmSpecificPostingGivenCassieLagAndGenerationCutover()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId(Tenant);
        var account = Uuid.CreateVersion4();
        var otherAccount = Uuid.CreateVersion4();
        var postingId = Uuid.CreateVersion4();
        var unrelatedId = Uuid.CreateVersion4();
        var laterUnrelatedId = Uuid.CreateVersion4();
        var supersedingId = Uuid.CreateVersion4();
        const long amount = 125;
        const long nextVersion = CassieAccountRepository.SchemaVersion + 1;
        var pattern = EventStreamPattern.ForPattern(Tenant, AccountsPortiaExtensions.StreamArea);
        var serving = CheckpointIdentity.ForVersion(AccountsPortiaExtensions.ProjectorName, pattern, CassieAccountRepository.SchemaVersion);
        var replacement = CheckpointIdentity.ForVersion(serving.ComponentName, pattern, nextVersion);
        var period = BalancePeriod.StreamFor(tenant, account, 0);
        var transaction = Transaction.StreamFor(tenant, postingId);
        await using var test = await fixture.CreateTestAsync(AddFitzAndCassieAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", CassieSettings, ct);
        using var client = AuthenticatedClient(api, account);
        using var otherClient = AuthenticatedClient(api, otherAccount);
        using var firstOpened = await OpenFundedAsync(client, account, ct);
        using var secondOpened = await OpenFundedAsync(otherClient, otherAccount, ct);
        var events = api.Services.GetRequiredService<IEventStore>();
        var view = api.Services.GetRequiredService<IAccountProjectionView>();
        var balanceReader = api.Services.GetRequiredService<IAccountReadRepository>();
        ProjectionSnapshot<AccountProjectionEntry?> baseline;

        await using (var worker = await test.StartHostAsync<AccountsWorker>("seed", CassieSettings, ct))
        {
            await worker.WaitForProcessorAsync<AccountProjector>(ct: ct);
            baseline = (await view.ReadAsync(serving, account, ct)).Value;
            using var unrelated = await PostAsync(otherClient, otherAccount, unrelatedId, amount);
            _ = unrelated.EnsureSuccessStatusCode();
            await worker.WaitForProcessorAsync<AccountProjector>(ct: ct);
        }

        var unrelatedPosting = Assert.IsType<DomainEventRecord>(
            await events.ReadRecordAsync(Transaction.StreamFor(tenant, unrelatedId), 1, ct));
        await using var rebuilt = new ApplicationFixture(builder =>
        {
            builder.Services.AddSingleton(events);
            _ = builder.AddCassie(test.Settings["ConnectionStrings:Cassie"]).AddAccountProjection(replacement)
                .AddProjectionStore(services => new CassieAccountRepository(
                    services.GetRequiredService<CassieProjectionDatabase>(), replacement, nextVersion),
                    typeof(IAccountProjectionRepository), typeof(IAccountProjectionView));
        });
        var replacementView = rebuilt.Services.GetRequiredService<IAccountProjectionView>();

        // Act
        using var posted = await PostAsync(client, account, postingId, amount);
        using var status = await client.GetAsync(Route(account) + $"/postings/{postingId}", ct);
        var statusBody = await status.Content.ReadFromJsonAsync<JsonElement>(ct);
        var settledRecord = Assert.IsType<DomainEventRecord>(await events.ReadRecordAsync(period, 2, ct));
        var postingRecord = Assert.IsType<DomainEventRecord>(await events.ReadRecordAsync(transaction, 1, ct));
        var committed = DomainEventPosition.FromRecord(settledRecord);
        var stale = await view.ReadAsync(serving, account, ct);
        var ordinary = await ReadBalanceAsync(client, account, ct);
        var freshness = await balanceReader.ReadWithFreshnessAsync(tenant, account, ct);
        var sameValueOther = await view.ReadAsync(serving, otherAccount, ct);
        var staleProof = VerifyWrite(stale, serving, account, committed);
        var otherProof = VerifyWrite(sameValueOther, serving, account, committed);
        Result<ProjectionSnapshot<AccountProjectionEntry?>> caughtUp;
        Result<ProjectionSnapshot<AccountProjectionEntry?>> afterUnrelated;
        DomainEventRecord? laterUnrelatedPosting;

        await using (var worker = await test.StartHostAsync<AccountsWorker>("catch-up", CassieSettings, ct))
        {
            await worker.WaitForProcessorAsync<AccountProjector>(ct: ct);
            caughtUp = await view.ReadAsync(serving, account, ct);
            using var unrelated = await PostAsync(otherClient, otherAccount, laterUnrelatedId, amount);
            _ = unrelated.EnsureSuccessStatusCode();
            laterUnrelatedPosting = await events.ReadRecordAsync(Transaction.StreamFor(tenant, laterUnrelatedId), 1, ct);
            await worker.WaitForProcessorAsync<AccountProjector>(ct: ct);
            afterUnrelated = await view.ReadAsync(serving, account, ct);
        }

        var beforeActivation = await replacementView.ReadAsync(replacement, account, ct);
        var activated = await rebuilt.RunProcessorUntilIdleAsync<AccountProjector>(ct: ct);
        var afterActivation = await replacementView.ReadAsync(replacement, account, ct);
        var oldVersion = await view.ReadAsync(serving, account, ct);
        using var superseding = await PostAsync(client, account, supersedingId, 45);
        _ = await rebuilt.RunProcessorUntilIdleAsync<AccountProjector>(ct: ct);
        var afterSuperseding = await replacementView.ReadAsync(replacement, account, ct);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, posted.StatusCode);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal((int)PostingState.Accepted, statusBody.GetProperty("state").GetInt32());
        var settlement = Assert.IsType<BalanceSettled>(settledRecord.Event);
        Assert.True(settlement.Accepted);
        Assert.Equal((account, 0L, postingId, amount), (settlement.AccountId, settlement.Period, settlement.TransactionId, settlement.AmountCents));
        Assert.Equal(period, committed.Stream);
        Assert.NotEqual(Uuid.Empty, committed.EventId);
        var terminal = Assert.IsType<TransactionPosted>(postingRecord.Event);
        Assert.Equal((account, postingId, amount, 2UL), (terminal.AccountId, terminal.Metadata.AggregateId, terminal.AmountCents, terminal.Metadata.AggregateVersion));
        Assert.Equal(transaction, postingRecord.Stream);
        Assert.NotEqual(DomainEventPosition.FromRecord(postingRecord), committed);
        Assert.Equal(new AccountReadModel(account, 500), ordinary);
        Assert.Equal(ProjectionFreshnessStatus.Behind, freshness.Value.Freshness.Status);
        Assert.Equal(baseline.Model, stale.Value.Model);
        Assert.NotEqual(baseline.Checkpoint, stale.Value.Checkpoint);
        Assert.Equal(DomainEventPosition.FromRecord(unrelatedPosting), stale.Value.Source);
        Assert.Equal(stale.Value.Checkpoint, sameValueOther.Value.Checkpoint);
        Assert.Equal(new AccountReadModel(otherAccount, 625), sameValueOther.Value.Model?.Balance);
        AssertUnavailable(staleProof);
        AssertUnavailable(otherProof);
        AssertWrite(caughtUp, serving, account, committed);
        AssertUnavailable(VerifyWrite(caughtUp, serving, account, committed with { EventId = Uuid.CreateVersion4() }));
        Assert.Equal(DomainEventPosition.FromRecord(Assert.IsType<DomainEventRecord>(laterUnrelatedPosting)), afterUnrelated.Value.Source);
        Assert.NotEqual(caughtUp.Value.Checkpoint, afterUnrelated.Value.Checkpoint);
        AssertWrite(afterUnrelated, serving, account, committed);
        AssertUnavailable(VerifyWrite(beforeActivation, replacement, account, committed));
        Assert.Equal(activated, afterActivation.Value.Checkpoint);
        AssertUnavailable(VerifyWrite(afterActivation, serving, account, committed));
        AssertWrite(afterActivation, replacement, account, committed);
        AssertUnavailable(VerifyWrite(oldVersion, serving, account, committed));
        Assert.Equal(HttpStatusCode.NoContent, superseding.StatusCode);
        Assert.Equal(new AccountReadModel(account, 670), afterSuperseding.Value.Model?.Balance);
        AssertUnavailable(VerifyWrite(afterSuperseding, replacement, account, committed));

        Task<HttpResponseMessage> PostAsync(HttpClient owner, Uuid recipient, Uuid id, long cents) =>
            owner.PostAsJsonAsync(Route(recipient) + "/deposits", new { amount_cents = cents, deposit_id = id.ToString() }, ct);

        static void AssertWrite(
            Result<ProjectionSnapshot<AccountProjectionEntry?>> read,
            CheckpointIdentity identity,
            Uuid owner,
            DomainEventPosition source
        )
        {
            var result = VerifyWrite(read, identity, owner, source);
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal(new AccountReadModel(owner, 625), result.Value);
        }
    }

    static Result<AccountReadModel> VerifyWrite(
        Result<ProjectionSnapshot<AccountProjectionEntry?>> read,
        CheckpointIdentity expected,
        Uuid account,
        DomainEventPosition committed
    )
    {
        if (!read.IsSuccess)
            return read.Error;

        var snapshot = read.Value;
        return snapshot.Identity == expected && committed.Stream.Realm == expected.Pattern.Realm &&
            committed.Stream.Area == expected.Pattern.Area && snapshot.Model is { } model &&
            model.Balance.AccountId == account && model.History.Latest == committed
            ? model.Balance
            : RequestError.Unavailable("The selected balance does not yet confirm this committed write.");
    }

    static void AssertUnavailable(Result<AccountReadModel> read)
    {
        Assert.Equal(RequestErrorKind.Unavailable, read.Error?.Kind);
        Assert.True(read.Error?.IsTransient);
    }
}
