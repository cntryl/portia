using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Acme.Accounts.Tests.Support;
using ModelContextProtocol.Client;

[assembly: AssemblyFixture(typeof(PortiaXunitFixture))]
[assembly: AssemblyFixture(typeof(FitzTestFixture))]
[assembly: AssemblyFixture(typeof(CassieTestFixture))]

namespace Acme.Accounts.Functional.Tests;

/// <summary>Shares Accounts host setup across independent xUnit test classes.</summary>
public abstract class AccountHostTest(PortiaXunitFixture fixture, FitzTestFixture fitz, CassieTestFixture cassie)
{
    private protected PortiaXunitFixture Fixture { get; } = fixture;
    private protected FitzTestFixture Fitz { get; } = fitz;

    private protected const string Tenant = "demo";
    private protected static readonly PortiaHostOptions Settings = new()
    {
        Settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Accounts:Tenant"] = Tenant,
            ["Accounts:ShareBalanceReads"] = "true",
            ["Fitz:ApplicationName"] = "portia-accounts-tests",
            ["Fitz:ShardCount"] = "4",
            ["Fitz:ReconciliationInterval"] = "00:00:00.100"
        }
    };
    private protected static readonly PortiaHostOptions CassieSettings = new()
    {
        Settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
        {
            ["Accounts:ProjectionProvider"] = "Cassie"
        }
    };

    private protected async ValueTask AddFitzAndPostgresAsync(TestResources resources, CancellationToken ct)
    {
        await Fitz.AddBrokerAsync(resources, ct);
        _ = resources.Own(await PostgresTestDatabase.StartAsync(ct));
    }

    private protected async ValueTask AddFitzAndCassieAsync(TestResources resources, CancellationToken ct)
    {
        await Fitz.AddBrokerAsync(resources, ct);
        await cassie.AddDatabaseAsync(resources, ct);
    }

    private protected static ValueTask<AccountReadModel?> WaitForBalanceAsync(HttpClient client, Uuid account, long cents, CancellationToken ct) =>
        PortiaTest.WaitForOutcomeAsync($"account {account} balance to reach {cents} cents",
            token => ReadBalanceAsync(client, account, token), balance => balance?.BalanceCents == cents, ct: ct);

    // A balance appears with its settlement event, before the projection has passed the transaction's closing
    // event. Until then a new withdrawal is refused as stale, so a client repeats the same request.
    private protected static async ValueTask<HttpResponseMessage> WithdrawWhenFreshAsync<T>(HttpClient client, Uuid account, T withdrawal, CancellationToken ct) =>
        (await PortiaTest.WaitForOutcomeAsync($"account {account} projection to catch up with its events",
            async token => await client.PostAsJsonAsync(Route(account) + "/withdrawals", withdrawal, token),
            static response => response.StatusCode != HttpStatusCode.ServiceUnavailable, ct: ct))!;

    private protected static async ValueTask<AccountReadModel?> ReadBalanceAsync(HttpClient client, Uuid account, CancellationToken ct)
    {
        using var response = await client.GetAsync(Route(account), ct);

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable)
            return null;

        _ = response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(AccountsJsonContext.Default.AccountReadModel, ct);
    }

    private protected static string Route(Uuid account) => $"/tenants/{Tenant}/accounts/{account}";

    private protected static PortiaHostOptions PostgresSettings(
        string connectionString,
        string? generation = null,
        string applicationName = "portia-accounts-tests"
    )
    {
        var settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
        {
            ["Accounts:ProjectionProvider"] = "Postgres",
            ["ConnectionStrings:AccountsProjection"] = connectionString,
            ["Fitz:ApplicationName"] = applicationName
        };

        if (generation is not null)
            settings["Accounts:ProjectionGeneration"] = generation;

        return new PortiaHostOptions { Settings = settings };
    }

    private protected static Task<HttpResponseMessage> OpenAsync(HttpClient client, Uuid account, CancellationToken ct) =>
        client.PostAsync(Route(account) + "/open", null, ct);

    private protected static async Task<HttpResponseMessage> OpenFundedAsync(HttpClient client, Uuid account, CancellationToken ct)
    {
        var opened = await OpenAsync(client, account, ct);

        try
        {
            _ = opened.EnsureSuccessStatusCode();
            using var funded = await DepositAsync(client, account, 500, ct);
            _ = funded.EnsureSuccessStatusCode();
            return opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    private protected static Task<HttpResponseMessage> DepositAsync(HttpClient client, Uuid account, long cents, CancellationToken ct) =>
        client.PostAsJsonAsync(Route(account) + "/deposits",
            new { amount_cents = cents, deposit_id = Uuid.CreateVersion4().ToString() }, ct);

    private protected static HttpClient AuthenticatedClient(PortiaTestHost api, Uuid account)
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Add("X-Demo-Tenant", Tenant);
        client.DefaultRequestHeaders.Add("X-Demo-Account", account.ToString());
        return client;
    }

    private protected static Task<McpClient> ConnectMcpAsync(HttpClient client, CancellationToken ct)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp")
        }, client, null);
        return McpClient.CreateAsync(transport, cancellationToken: ct);
    }
}
