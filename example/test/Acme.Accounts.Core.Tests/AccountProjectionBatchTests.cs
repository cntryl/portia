using System.Linq;
using Microsoft.Extensions.Configuration;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Core.Features.Transactions.Aggregates;

namespace Acme.Accounts.Core.Tests;

/// <summary>Exercises the generated dispatcher's handling of contiguous postings.</summary>
public sealed class AccountProjectionBatchTests
{
    /// <summary>An opening separates posting groups, and each group records its last posting for each account.</summary>
    [Fact]
    public async Task ShouldWriteEachAccountOncePerGroupGivenInterleavedPostingsAndAnOpening()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("north");
        var first = Uuid.CreateVersion4();
        var second = Uuid.CreateVersion4();
        var third = Uuid.CreateVersion4();
        var repository = new InMemoryAccountRepository(tenant, null);
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddSingleton(repository);
            _ = builder.Services.AddSingleton<IAccountReadRepository>(repository);
            _ = builder.AddAccountsFeature(tenant, new ConfigurationBuilder().Build()).AddTransactionsFeature()
                .AddProjectionStore<IAccountProjectionRepository, InMemoryAccountRepository>(
                    AccountsPortiaExtensions.ProjectorName)
                .AddAccountProjection(AccountsPortiaExtensions.BalanceProjection());
        });
        Assert.True((await app.SendAsync(new OpenAccount(tenant, first), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, second), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([tenant], ct);
        repository.Writes.Clear();
        await DepositAsync(first, 10);
        await DepositAsync(second, 50);
        var firstGroupEnd = await DepositAsync(first, 20);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, third), RequestActor.System, ct)).IsSuccess);
        await DepositAsync(third, 15);
        await DepositAsync(first, 30);
        await DepositAsync(second, 70);
        var secondGroupEnd = await DepositAsync(first, 40);

        // Act
        await app.RunUntilIdleAsync([tenant], ct);

        // Assert
        Assert.Equal(6, repository.Writes.Count);
        Assert.Equal(third, repository.Writes[2].Account);
        Assert.Equal(new[] { firstGroupEnd, secondGroupEnd }, repository.Writes.Where(write => write.Account == first)
            .Select(write => write.Latest.EventId));
        Assert.Equal(100, (await repository.GetAsync(tenant, first, ct)).Value.BalanceCents);
        Assert.Equal(120, (await repository.GetAsync(tenant, second, ct)).Value.BalanceCents);
        Assert.Equal(15, (await repository.GetAsync(tenant, third, ct)).Value.BalanceCents);

        async Task<Uuid> DepositAsync(Uuid account, long cents)
        {
            var id = Uuid.CreateVersion4();
            Assert.True((await app.SendAsync(new DepositFunds(tenant, account, cents, id), RequestActor.System, ct)).IsSuccess);
            var events = app.Services.GetRequiredService<IDomainEventReader>();
            var record = await events.ReadRecordAsync(Transaction.StreamFor(tenant, id), 0, ct);
            return record!.Event.Metadata.EventId;
        }
    }
}
