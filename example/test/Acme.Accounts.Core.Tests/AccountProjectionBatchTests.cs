using System.Linq;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Microsoft.Extensions.Configuration;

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
            _ = builder.Services.AddScoped<IAccountProjectionRepository>(_ => repository);
            _ = builder.Services.AddSingleton<IAccountReadRepository>(repository);
            _ = builder.AddAccountsFeature(tenant, new ConfigurationBuilder().Build()).AddTransactionsFeature()
                .AddAccountProjection(new ProjectorIdentity(AccountsPortiaExtensions.BalanceProjection.Name,
                    EventStreamPattern.ForTenant(AccountsPortiaExtensions.StreamArea)));
        });
        Assert.True((await app.SendAsync(new OpenAccount(tenant, first), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new OpenAccount(tenant, second), RequestActor.System, ct)).IsSuccess);
        await app.RunUntilIdleAsync([tenant], ct);
        repository.Writes.Clear();
        var events = app.Services.GetRequiredService<IEventStore>();
        var positions = new Dictionary<Uuid, ulong>();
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
            var position = positions.GetValueOrDefault(account);
            var aggregate = Uuid.CreateVersion5(account, "0");
            var decision = DomainEventSeed.Attach(new BalanceSettled(account, 0, Uuid.CreateVersion4(), cents, true),
                aggregate, position + 1);
            await events.AppendAsync(BalancePeriod.StreamFor(tenant, account, 0), position, [decision], ct);
            positions[account] = position + 1;
            return decision.Metadata.EventId;
        }
    }
}
