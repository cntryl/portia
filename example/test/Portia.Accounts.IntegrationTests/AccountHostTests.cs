using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Portia.Accounts;

[assembly: AssemblyFixture(typeof(PortiaXunitFixture))]

namespace Portia.Accounts.Tests;

/// <summary>Exercises the Accounts API and Worker using real demo authentication and Fitz.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountHostTests(PortiaXunitFixture fixture)
{
    const string Tenant = "demo";
    static readonly WorkloadIdentity Projector = new(AccountRepository.ProjectorName, new TenantId(Tenant));
    static readonly PortiaHostOptions Settings = new()
    {
        Settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Accounts:Tenant"] = Tenant,
            ["Fitz:ApplicationName"] = "portia-accounts-tests"
        }
    };

    /// <summary>Projects an account opened over HTTP before the Worker starts.</summary>
    [Fact]
    public async Task ShouldProjectOpenedAccountGivenWorkerStartsLater()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await fixture.CreateTestAsync(ct: ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenAsync(client, account, ct);
        using var before = await client.GetAsync(Route(account), ct);

        // Act
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct);
        await worker.WaitForProcessorAsync(Projector, ct: ct);
        var balance = await client.GetFromJsonAsync(Route(account), AccountsJsonContext.Default.AccountReadModel, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, before.StatusCode);
        Assert.NotNull(balance);
        Assert.Equal(account, balance.AccountId);
        Assert.Equal(500, balance.BalanceCents);
        Assert.NotNull(test.Endpoints.FitzEndpoint);
        Assert.Null(test.Endpoints.CassieConnectionString);
    }

    /// <summary>Projects a deposit committed while the Worker was stopped, through the original API.</summary>
    [Fact]
    public async Task ShouldProjectDepositGivenWorkerRestart()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await fixture.CreateTestAsync(ct: ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenAsync(client, account, ct);
        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct))
            await worker.WaitForProcessorAsync(Projector, ct: ct);

        using var deposited = await client.PostAsJsonAsync(Route(account) + "/deposits",
            new { account_id = account.ToString(), amount_cents = 125 }, ct);
        var before = await client.GetFromJsonAsync(Route(account), AccountsJsonContext.Default.AccountReadModel, ct);

        // Act
        await using var restarted = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct);
        await restarted.WaitForProcessorAsync(Projector, ct: ct);
        var after = await client.GetFromJsonAsync(Route(account), AccountsJsonContext.Default.AccountReadModel, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.True(deposited.IsSuccessStatusCode, $"Deposit returned {deposited.StatusCode}.");
        Assert.Equal(500, before?.BalanceCents);
        Assert.Equal(625, after?.BalanceCents);
    }

    /// <summary>Rejects a signed-in principal without a grant for the destination account.</summary>
    [Fact]
    public async Task ShouldDenyOpenGivenGrantForDifferentAccount()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await fixture.CreateTestAsync(ct: ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var otherAccount = AuthenticatedClient(api, Uuid.CreateVersion4());

        // Act
        using var denied = await OpenAsync(otherAccount, Uuid.CreateVersion4(), ct);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    /// <summary>Uses the same account ID in a second environment with a separate Fitz broker.</summary>
    [Fact]
    public async Task ShouldFindNoAccountGivenSecondEnvironment()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var first = await fixture.CreateTestAsync(ct: ct);
        await using var firstApi = await first.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        await using var firstWorker = await first.StartHostAsync<AccountsWorker>("worker", Settings, ct);
        using var original = AuthenticatedClient(firstApi, account);
        using var opened = await OpenAsync(original, account, ct);
        await firstWorker.WaitForProcessorAsync(Projector, ct: ct);
        var existing = await original.GetFromJsonAsync(Route(account), AccountsJsonContext.Default.AccountReadModel, ct);

        // Act
        await using var second = await fixture.CreateTestAsync(ct: ct);
        await using var secondApi = await second.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var isolated = AuthenticatedClient(secondApi, account);
        using var absent = await isolated.GetAsync(Route(account), ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(500, existing?.BalanceCents);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.NotEqual(first.Endpoints.FitzEndpoint, second.Endpoints.FitzEndpoint);
    }

    static string Route(Uuid account) => $"/tenants/{Tenant}/accounts/{account}";

    static Task<HttpResponseMessage> OpenAsync(HttpClient client, Uuid account, CancellationToken ct) =>
        client.PostAsJsonAsync(Route(account) + "/open",
            new { account_id = account.ToString(), initial_balance_cents = 500 }, ct);

    static HttpClient AuthenticatedClient(PortiaTestHost api, Uuid account)
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Add("X-Demo-Tenant", Tenant);
        client.DefaultRequestHeaders.Add("X-Demo-Account", account.ToString());
        return client;
    }
}
