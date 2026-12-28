using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Acme.Accounts.Host.Mcp;
using Cntryl.Cassie.Connection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Acme.Accounts.Functional.Tests;

/// <summary>Exercises Cassie balances and competing debits through the Accounts hosts.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountCassieHostTests(PortiaXunitFixture fixture, FitzTestFixture fitz, CassieTestFixture cassie)
    : AccountHostTest(fixture, fitz, cassie)
{
    /// <summary>Both entry points expose the same authorized paging query over committed Cassie balances.</summary>
    [Fact]
    public async Task ShouldPageBalancesAcrossHttpAndMcpGivenHostedCassieProjection()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var first = Uuid.CreateVersion4();
        var second = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(AddFitzAndCassieAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", CassieSettings, ct);
        using var firstClient = AuthenticatedClient(api, first);
        using var secondClient = AuthenticatedClient(api, second);
        using var funded = await OpenFundedAsync(firstClient, first, ct);
        using var opened = await OpenAsync(secondClient, second, ct);
        _ = opened.EnsureSuccessStatusCode();
        using var directory = AuthenticatedClient(api, first);
        directory.DefaultRequestHeaders.Add("X-Demo-Balance-Directory", "true");
        const string path = "/tenants/" + Tenant + "/accounts/balances";
        using var unavailable = await directory.GetAsync(path, ct);
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", CassieSettings, ct);
        _ = await WaitForBalanceAsync(firstClient, first, 500, ct);
        _ = await WaitForBalanceAsync(secondClient, second, 0, ct);
        await using var mcpHost = await test.StartWebHostAsync<AccountsMcp>("mcp", CassieSettings, ct);
        using var mcpHttp = AuthenticatedClient(mcpHost, first);
        mcpHttp.DefaultRequestHeaders.Add("X-Demo-Balance-Directory", "true");
        await using var mcp = await ConnectMcpAsync(mcpHttp, ct);

        // Act
        using var firstPage = await directory.GetAsync(path + "?limit=1&includeTotal=true", ct);
        var page = await firstPage.Content.ReadFromJsonAsync<JsonElement>(ct);
        var cursor = page.GetProperty("nextCursor").GetString();
        var continuation = await mcp.CallToolAsync("accounts.list_balances", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tenant"] = Tenant,
            ["page"] = new { cursor, limit = 1 }
        }, cancellationToken: ct);
        var invalidPage = await mcp.CallToolAsync("accounts.list_balances", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tenant"] = Tenant,
            ["page"] = new { limit = 201 }
        }, cancellationToken: ct);
        var tools = await mcp.ListToolsAsync(cancellationToken: ct);
        using var denied = await firstClient.GetAsync(path, ct);
        using var filtered = await directory.GetAsync(path + "?minimum_balance_cents=0.01&includeTotal=true", ct);
        var matchingBalances = await filtered.Content.ReadFromJsonAsync<JsonElement>(ct);
        using var wrongFilter = await directory.GetAsync(path + "?cursor=" + cursor + "&minimum_balance_cents=1", ct);
        using var negativeMinimum = await directory.GetAsync(path + "?minimum_balance_cents=-0.1", ct);
        using var malformed = await directory.GetAsync(path + "?cursor=not-a-cursor", ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.Equal(HttpStatusCode.OK, firstPage.StatusCode);
        var firstRow = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(first.ToString(), firstRow.GetProperty("account_id").GetString());
        Assert.Equal(500, firstRow.GetProperty("balance_cents").GetDecimal());
        Assert.Equal(2, page.GetProperty("total").GetInt64());
        Assert.NotNull(cursor);
        Assert.False(continuation.IsError);
        var rest = continuation.StructuredContent!.Value.GetProperty("result");
        var secondRow = Assert.Single(rest.GetProperty("items").EnumerateArray());
        Assert.Equal(second.ToString(), secondRow.GetProperty("account_id").GetString());
        Assert.Equal(0, secondRow.GetProperty("balance_cents").GetDecimal());
        Assert.False(rest.TryGetProperty("nextCursor", out _));
        Assert.False(rest.TryGetProperty("total", out _));
        var tool = Assert.Single(tools, tool => tool.Name == "accounts.list_balances");
        Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.Equal(200, tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("page")
            .GetProperty("properties").GetProperty("limit").GetProperty("maximum").GetInt32());
        Assert.True(invalidPage.IsError);
        Assert.Equal("Validation", JsonSerializer.SerializeToElement(invalidPage.Meta?["portia/error"]).GetProperty("kind").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, filtered.StatusCode);
        Assert.Equal(1, matchingBalances.GetProperty("total").GetInt64());
        Assert.Equal(first.ToString(), Assert.Single(matchingBalances.GetProperty("items").EnumerateArray())
            .GetProperty("account_id").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, wrongFilter.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, negativeMinimum.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    /// <summary>A query host uses the replayed Cassie generation with SELECT-only credentials.</summary>
    [Fact]
    public async Task ShouldReadReplayedBalanceGivenCassieReadOnlyMcpHost()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(AddFitzAndCassieAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", CassieSettings, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenFundedAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();
        using var before = await client.GetAsync(Route(account), ct);
        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", CassieSettings, ct))
            _ = await WaitForBalanceAsync(client, account, 500, ct);

        var source = api.Services.GetRequiredService<CassieProjectionDatabase>().DataSource;
        var readerConnection = await CreateCassieReaderAsync(source, ct);
        var settings = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(CassieSettings.Settings!, StringComparer.Ordinal)
            {
                ["Accounts:CassieReadOnly"] = "true",
                ["ConnectionStrings:Cassie"] = readerConnection
            }
        };

        // Act
        await using var host = await test.StartWebHostAsync<AccountsMcp>("read-only-mcp", settings, ct);
        using var http = AuthenticatedClient(host, account);
        await using var mcp = await ConnectMcpAsync(http, ct);
        var result = await mcp.CallToolAsync("accounts.get_account", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tenant"] = Tenant,
            ["account_id"] = account.ToString()
        }, cancellationToken: ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, before.StatusCode);
        Assert.False(result.IsError);
        Assert.Equal(500, result.StructuredContent?.GetProperty("result").GetProperty("balance_cents").GetInt64());
    }

    static async ValueTask<string> CreateCassieReaderAsync(CassieDataSource source, CancellationToken ct)
    {
        var settings = new CassieConnectionStringBuilder(source.ConnectionString);
        var role = $"accounts_reader_{Guid.NewGuid():N}";
        var password = Guid.NewGuid().ToString("N");

        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT table_name FROM information_schema.tables WHERE table_name LIKE 'portia_versions_%'";
        var versions = Assert.IsType<string>(await command.ExecuteScalarAsync(ct));
        string[] statements =
        [
            $"CREATE ROLE {role} LOGIN PASSWORD '{password}'",
            $"GRANT CONNECT ON DATABASE \"{settings.Database}\" TO {role}",
            $"GRANT USAGE ON SCHEMA public TO {role}",
            $"GRANT SELECT ON TABLE public.portia_projection_checkpoints TO {role}",
            $"GRANT SELECT ON TABLE public.account_ledger_balances TO {role}",
            $"GRANT SELECT ON TABLE public.\"{versions}\" TO {role}"
        ];

        foreach (var statement in statements)
        {
            command.CommandText = statement;
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        settings.Username = role;
        settings.Password = password;
        return settings.ConnectionString;
    }

    /// <summary>One ledger decision refuses a debit after both callers observe the same Cassie balance.</summary>
    [Fact]
    public async Task ShouldRefuseOneDebitGivenTwoHostedCassieWithdrawalsShareAnObservation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var rendezvous = new WithdrawalRendezvous();
        var options = new PortiaHostOptions
        {
            Settings = CassieSettings.Settings,
            ConfigureServices = services =>
            {
                var registered = services.Last(service => service.ServiceType == typeof(IAccountReadRepository));
                services.Replace(ServiceDescriptor.Scoped<IAccountReadRepository>(provider =>
                    new CoordinatedBalanceReads((IAccountReadRepository)registered.ImplementationFactory!(provider),
                        rendezvous)));
            }
        };
        await using var test = await Fixture.CreateTestAsync(AddFitzAndCassieAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenFundedAsync(client, account, ct);
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", CassieSettings, ct);
        _ = await WaitForBalanceAsync(client, account, 500, ct);
        var route = Route(account) + "/withdrawals";

        // Act
        var first = client.PostAsJsonAsync(route, new { withdrawal_id = Uuid.CreateVersion4().ToString(), amount_cents = 300 }, ct);
        var second = client.PostAsJsonAsync(route, new { withdrawal_id = Uuid.CreateVersion4().ToString(), amount_cents = 300 }, ct);
        using var postedFirst = await first;
        using var postedSecond = await second;
        var balance = await WaitForBalanceAsync(client, account, 200, ct);

        // Assert
        HttpStatusCode[] expected = [HttpStatusCode.NoContent, HttpStatusCode.Conflict];
        Assert.Equal(expected, new[] { postedFirst.StatusCode, postedSecond.StatusCode }.Order());
        Assert.Equal(new AccountReadModel(account, 200), balance);
    }

    sealed class WithdrawalRendezvous
    {
        readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _reads;

        internal async ValueTask SynchronizeAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _reads) == 2)
                _arrived.TrySetResult();

            await _arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    sealed class CoordinatedBalanceReads(
        IAccountReadRepository inner,
        WithdrawalRendezvous rendezvous
    ) : IAccountReadRepository
    {
        public ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
            inner.GetAsync(tenant, accountId, ct);

        public ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ReadWithFreshnessAsync(
            TenantId tenant,
            Uuid accountId,
            CancellationToken ct
        ) => inner.ReadWithFreshnessAsync(tenant, accountId, ct);

        public async ValueTask<Result<AccountReadModel>> ReadCaughtUpAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
        {
            var result = await inner.ReadCaughtUpAsync(tenant, accountId, ct);
            await rendezvous.SynchronizeAsync(ct);
            return result;
        }
    }
}
