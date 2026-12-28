using System.Net;
using System.Net.Http.Json;
using Acme.Accounts.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Acme.Accounts.Functional.Tests;

/// <summary>Exercises projection lag and recovery across worker restarts.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountWorkerRestartTests(PortiaXunitFixture fixture, FitzTestFixture fitz, CassieTestFixture cassie)
    : AccountHostTest(fixture, fitz, cassie)
{
    /// <summary>A new withdrawal requires a caught-up balance and replay confirms an existing posting.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRequireFreshBalanceGivenNewProjectionBasedWithdrawal(bool useCassie)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var first = Uuid.CreateVersion4().ToString();
        var second = new { withdrawal_id = Uuid.CreateVersion4().ToString(), amount_cents = 75 };
        var route = Route(account) + "/withdrawals";
        var options = useCassie ? CassieSettings : Settings;
        await using var test = await Fixture.CreateTestAsync(useCassie ? AddFitzAndCassieAsync : Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenFundedAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();

        using var uninitialized = await client.GetAsync(Route(account), ct);
        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", options, ct))
            _ = await WaitForBalanceAsync(client, account, 500, ct);

        // Act
        using var projected = await client.PostAsJsonAsync(route, new { withdrawal_id = first, amount_cents = 125 }, ct);
        using var replay = await client.PostAsJsonAsync(route, new { withdrawal_id = first, amount_cents = 125 }, ct);
        using var stale = await client.PostAsJsonAsync(route, second, ct);
        await using var restarted = await test.StartHostAsync<AccountsWorker>("worker", options, ct);
        _ = await WaitForBalanceAsync(client, account, 375, ct);
        using var caughtUp = await WithdrawWhenFreshAsync(client, account, second, ct);
        var balance = await WaitForBalanceAsync(client, account, 300, ct);
        using var insufficient = await WithdrawWhenFreshAsync(client, account,
            new { withdrawal_id = Uuid.CreateVersion4().ToString(), amount_cents = 301 }, ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, uninitialized.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, projected.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, stale.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, caughtUp.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, insufficient.StatusCode);
        Assert.Equal(new AccountReadModel(account, 300), balance);
    }

    /// <summary>Projects a deposit committed while the Worker was stopped, through the original API.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldProjectDepositGivenWorkerRestart(bool usePostgres)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(usePostgres ? AddFitzAndPostgresAsync : Fitz.AddBrokerAsync, ct);
        var database = usePostgres ? test.GetResource<PostgresTestDatabase>() : null;
        var workerOptions = database is null ? Settings : PostgresSettings(database.ConnectionString);
        var apiOptions = database is null ? Settings : PostgresSettings(await database.CreateReadOnlyConnectionStringAsync(ct));
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", apiOptions, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenFundedAsync(client, account, ct);
        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", workerOptions, ct))
            _ = await WaitForBalanceAsync(client, account, 500, ct);

        using var deposited = await DepositAsync(client, account, 125, ct);
        using var before = await client.GetAsync(Route(account), ct);

        // Act
        await using var restarted = await test.StartHostAsync<AccountsWorker>("worker", workerOptions, ct);
        var after = await WaitForBalanceAsync(client, account, 625, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.True(deposited.IsSuccessStatusCode, $"Deposit returned {deposited.StatusCode}.");
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal(new AccountReadModel(account, 500),
            await before.Content.ReadFromJsonAsync(AccountsJsonContext.Default.AccountReadModel, ct));
        Assert.Equal(625, after?.BalanceCents);
    }

    /// <summary>An advisory observation includes other accounts' pending records in the same tenant projection.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldObserveWholeProjectionLagGivenAnotherAccountHasAnUnprojectedDeposit(bool usePostgres)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var unchanged = Uuid.CreateVersion4();
        var changed = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(usePostgres ? AddFitzAndPostgresAsync : Fitz.AddBrokerAsync, ct);
        var database = usePostgres ? test.GetResource<PostgresTestDatabase>() : null;
        var workerOptions = database is null ? Settings : PostgresSettings(database.ConnectionString);
        var apiOptions = database is null ? Settings : PostgresSettings(await database.CreateReadOnlyConnectionStringAsync(ct));
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", apiOptions, ct);
        using var unchangedClient = AuthenticatedClient(api, unchanged);
        using var changedClient = AuthenticatedClient(api, changed);
        using var first = await OpenFundedAsync(unchangedClient, unchanged, ct);
        _ = first.EnsureSuccessStatusCode();
        using var second = await OpenFundedAsync(changedClient, changed, ct);
        _ = second.EnsureSuccessStatusCode();
        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", workerOptions, ct))
        {
            _ = await WaitForBalanceAsync(unchangedClient, unchanged, 500, ct);
            _ = await WaitForBalanceAsync(changedClient, changed, 500, ct);
        }

        using var deposited = await DepositAsync(changedClient, changed, 125, ct);
        _ = deposited.EnsureSuccessStatusCode();
        await using var scope = api.Services.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountReadRepository>();
        var tenant = new TenantId(Tenant);

        // Act
        var observation = await accounts.ReadWithFreshnessAsync(tenant, unchanged, ct);
        using var fresh = await unchangedClient.GetAsync(Route(unchanged), ct);
        using var behind = await changedClient.GetAsync(Route(changed), ct);
        await using var restarted = await test.StartHostAsync<AccountsWorker>("worker", workerOptions, ct);
        var caughtUp = await PortiaTest.WaitForOutcomeAsync("the account projection to catch up",
            token => accounts.ReadWithFreshnessAsync(tenant, unchanged, token),
            result => result.IsSuccess && result.Value.Freshness.Status == ProjectionFreshnessStatus.CaughtUp, ct: ct);

        // Assert
        Assert.True(observation.IsSuccess);
        Assert.Equal(new AccountReadModel(unchanged, 500), observation.Value.Model);
        Assert.Equal(ProjectionFreshnessStatus.Behind, observation.Value.Freshness.Status);
        Assert.Equal(3UL, observation.Value.Freshness.PendingEvents);
        Assert.Equal(3UL, observation.Value.Freshness.PendingEventsLowerBound);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.Equal(new AccountReadModel(unchanged, 500),
            await fresh.Content.ReadFromJsonAsync(AccountsJsonContext.Default.AccountReadModel, ct));
        Assert.Equal(HttpStatusCode.OK, behind.StatusCode);
        Assert.Equal(new AccountReadModel(changed, 500),
            await behind.Content.ReadFromJsonAsync(AccountsJsonContext.Default.AccountReadModel, ct));
        Assert.Equal(observation.Value.Model, caughtUp.Value.Model);
        Assert.Equal(0UL, caughtUp.Value.Freshness.PendingEvents);
    }
}
