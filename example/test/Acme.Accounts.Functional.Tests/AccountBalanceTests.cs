using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Acme.Accounts.Core.Features.Accounts.Models;
using Acme.Accounts.Host.Mcp;
using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Acme.Accounts.Functional.Tests;

/// <summary>Exercises balance reads, cache admission and account grants.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountBalanceTests(PortiaXunitFixture fixture, FitzTestFixture fitz, CassieTestFixture cassie)
    : AccountHostTest(fixture, fitz, cassie)
{
    /// <summary>A conditional GET revalidates the balance and preserves request admission and errors.</summary>
    [Fact]
    public async Task ShouldReturnBodylessNotModifiedGivenMatchingVerifiedBalance()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var pending = Uuid.CreateVersion4();
        var missing = Uuid.CreateVersion4();
        var repositoryCalls = 0;
        var options = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
            {
                ["Accounts:BalanceConditionalRequests"] = "true",
                ["Accounts:ShareBalanceReads"] = "true"
            },
            ConfigureServices = services =>
            {
                var original = services.Last(service => service.ServiceType == typeof(IAccountReadRepository));
                services.Replace(ServiceDescriptor.Scoped<IAccountReadRepository>(provider =>
                    new CountedAccountReads((IAccountReadRepository)original.ImplementationFactory!(provider),
                        () => Interlocked.Increment(ref repositoryCalls))));
            }
        };
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var client = AuthenticatedClient(api, account);
        using var pendingClient = AuthenticatedClient(api, pending);
        using var missingClient = AuthenticatedClient(api, missing);
        using var outsideTenant = AuthenticatedClient(api, account);
        _ = outsideTenant.DefaultRequestHeaders.Remove("X-Demo-Tenant");
        outsideTenant.DefaultRequestHeaders.Add("X-Demo-Tenant", "outside-scope");
        outsideTenant.DefaultRequestHeaders.IfNoneMatch.ParseAdd("*");
        using var opened = await OpenFundedAsync(client, account, ct);
        using var pendingOpening = await OpenAsync(pendingClient, pending, ct);
        using var beforeProjection = await ConditionalAsync(pendingClient, pending, "*", ct);
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", options, ct);
        _ = await WaitForBalanceAsync(client, account, 500, ct);
        using var initial = await client.GetAsync(Route(account), ct);
        var initialTag = initial.Headers.ETag?.Tag ?? "\"missing\"";

        // Act
        using var unchanged = await ConditionalAsync(client, account, $"\"other\", {initialTag}", ct);
        var readsBeforeDenial = Volatile.Read(ref repositoryCalls);
        using var forbidden = await ConditionalAsync(missingClient, account, "*", ct);
        var readsAfterDenial = Volatile.Read(ref repositoryCalls);
        using var guarded = await outsideTenant.GetAsync($"/tenants/outside-scope/accounts/{account}", ct);
        using var notFound = await ConditionalAsync(missingClient, missing, "*", ct);
        using var deposit = await DepositAsync(client, account, 125, ct);
        _ = await WaitForBalanceAsync(client, account, 625, ct);
        using var changed = await ConditionalAsync(client, account, initialTag, ct);
        using var openApi = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", ct));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, beforeProjection.StatusCode);
        Assert.Equal("true", Assert.Single(beforeProjection.Headers.GetValues(ResultHttpExtensions.TransientHeaderName)));
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        Assert.Empty(await unchanged.Content.ReadAsByteArrayAsync(ct));
        Assert.True(initial.Headers.ETag?.IsWeak);
        Assert.Equal(initial.Headers.ETag, unchanged.Headers.ETag);
        Assert.True(unchanged.Headers.CacheControl?.Private);
        Assert.True(unchanged.Headers.CacheControl?.NoCache);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.True(readsBeforeDenial > 0);
        Assert.Equal(readsBeforeDenial, readsAfterDenial);
        Assert.Equal(HttpStatusCode.BadRequest, guarded.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.NotEqual(initial.Headers.ETag, changed.Headers.ETag);
        Assert.Equal(new AccountReadModel(account, 625),
            await changed.Content.ReadFromJsonAsync(AccountsJsonContext.Default.AccountReadModel, ct));
        var responses = openApi.RootElement.GetProperty("paths").GetProperty("/tenants/{tenant}/accounts/{account_id}")
            .GetProperty("get").GetProperty("responses");
        Assert.True(responses.GetProperty("200").GetProperty("content").TryGetProperty("application/json", out _));
        Assert.False(responses.GetProperty("304").TryGetProperty("content", out _));
    }

    /// <summary>A cache admission refusal is returned to the API caller as a retryable 503.</summary>
    [Fact]
    public async Task ShouldReturnServiceUnavailableGivenBalanceCacheCapacityRefusal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var release = new TaskCompletionSource<Result<AccountProjectionEntry?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new PortiaHostOptions
        {
            Settings = Settings.Settings,
            ConfigureServices = services => services.Replace(
                ServiceDescriptor.Singleton<IAccountProjectionView>(new BlockedProjectionView(release.Task)))
        };
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var client = AuthenticatedClient(api, account);
        client.Timeout = TimeSpan.FromSeconds(10);
        await using var scope = api.Services.CreateAsyncScope();
        var reads = scope.ServiceProvider.GetRequiredService<IAccountReadRepository>();
        // Hold one load and all four shared waiters in the API's actual balance cache.
        var admitted = Enumerable.Range(0, 5).Select(_ => reads.GetAsync(new TenantId(Tenant), account, ct).AsTask()).ToArray();
        HttpResponseMessage response;

        // Act
        try
        {
            response = await client.GetAsync(Route(account), ct);
        }
        finally
        {
            release.SetResult(RequestError.Unavailable("Test projection released."));
            await Task.WhenAll(admitted);
        }

        // Assert
        using (response)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("true", Assert.Single(response.Headers.GetValues(ResultHttpExtensions.TransientHeaderName)));
        }
    }

    sealed class CountedAccountReads(IAccountReadRepository inner, Action count) : IAccountReadRepository
    {
        public ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
        {
            count();
            return inner.GetAsync(tenant, accountId, ct);
        }

        public ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ReadWithFreshnessAsync(
            TenantId tenant,
            Uuid accountId,
            CancellationToken ct
        )
        {
            count();
            return inner.ReadWithFreshnessAsync(tenant, accountId, ct);
        }

        public ValueTask<Result<AccountReadModel>> ReadCaughtUpAsync(TenantId tenant, Uuid accountId, CancellationToken ct)
        {
            count();
            return inner.ReadCaughtUpAsync(tenant, accountId, ct);
        }
    }

    sealed class BlockedProjectionView(Task<Result<AccountProjectionEntry?>> release)
        : IAccountProjectionView
    {
        public ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadAsync(
            CheckpointIdentity identity,
            Uuid account,
            CancellationToken ct
        ) => throw new NotSupportedException();

        public ValueTask<Result<AccountProjectionEntry?>> ReadBalanceAsync(
            CheckpointIdentity identity,
            Uuid account,
            CancellationToken ct
        ) => new(release.WaitAsync(ct));
    }

    static async Task<HttpResponseMessage> ConditionalAsync(HttpClient client, Uuid account, string tags, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Route(account));
        request.Headers.IfNoneMatch.ParseAdd(tags);
        return await client.SendAsync(request, ct);
    }

    /// <summary>The MCP host reads the same projected balance and enforces the account grant.</summary>
    [Fact]
    public async Task ShouldReadBalanceGivenMcpCallerHasAccountGrant()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct);
        await using var mcp = await test.StartWebHostAsync<AccountsMcp>("mcp", Settings, ct);
        using var apiClient = AuthenticatedClient(api, account);
        using var opened = await OpenFundedAsync(apiClient, account, ct);
        _ = opened.EnsureSuccessStatusCode();
        _ = await WaitForBalanceAsync(apiClient, account, 500, ct);
        using var ownerHttp = AuthenticatedClient(mcp, account);
        using var outsiderHttp = AuthenticatedClient(mcp, Uuid.CreateVersion4());
        await using var owner = await ConnectMcpAsync(ownerHttp, ct);
        await using var outsider = await ConnectMcpAsync(outsiderHttp, ct);
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tenant"] = Tenant,
            ["account_id"] = account.ToString()
        };

        // Act
        var tools = await owner.ListToolsAsync(cancellationToken: ct);
        var balance = await owner.CallToolAsync("accounts.get_account", arguments, cancellationToken: ct);
        var denied = await outsider.CallToolAsync("accounts.get_account", arguments, cancellationToken: ct);

        // Assert
        Assert.Equal("accounts.get_account", Assert.Single(tools).Name);
        Assert.False(balance.IsError);
        Assert.Equal(500, balance.StructuredContent?.GetProperty("result").GetProperty("balance_cents").GetInt64());
        Assert.True(denied.IsError);
        Assert.Null(denied.StructuredContent);
        Assert.Equal("Forbidden", JsonSerializer.SerializeToElement(denied.Meta?["portia/error"]).GetProperty("kind").GetString());
    }

    /// <summary>An empty source and an empty projection can answer a missing-account query.</summary>
    [Fact]
    public async Task ShouldReturnNotFoundGivenEmptyCaughtUpProjection()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var client = AuthenticatedClient(api, account);
        await using var scope = api.Services.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountReadRepository>();

        // Act
        using var result = await client.GetAsync(Route(account), ct);
        var observation = await accounts.ReadWithFreshnessAsync(new TenantId(Tenant), account, ct);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.True(observation.IsSuccess);
        Assert.Null(observation.Value.Model);
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, observation.Value.Freshness.Status);
    }

    /// <summary>Dropping an account's stream invalidates its balance even when another account owns the area tail.</summary>
    [Fact]
    public async Task ShouldRefuseBalanceGivenOnlyItsResourceWasDropped()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var dropped = Uuid.CreateVersion4();
        var retained = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var droppedClient = AuthenticatedClient(api, dropped);
        using var retainedClient = AuthenticatedClient(api, retained);
        using var first = await OpenFundedAsync(droppedClient, dropped, ct);
        _ = first.EnsureSuccessStatusCode();
        using var second = await OpenFundedAsync(retainedClient, retained, ct);
        _ = second.EnsureSuccessStatusCode();

        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct))
        {
            _ = await WaitForBalanceAsync(droppedClient, dropped, 500, ct);
            _ = await WaitForBalanceAsync(retainedClient, retained, 500, ct);
        }

        var area = EventStreamPattern.ForPattern(Tenant, AccountsPortiaExtensions.StreamArea);
        var events = api.Services.GetRequiredService<IDomainEventReader>();
        var tail = await events.GetTailCursorAsync(area, ct);
        var stream = new EventStreamAddress(Tenant, AccountsPortiaExtensions.StreamArea, dropped.ToString());
        await api.Services.GetRequiredService<IFitzClientAccessor>().Client.Stream.DropAsync(stream.ToString(), StreamCommitMode.Sync, ct);

        // Act
        using var balance = await droppedClient.GetAsync(Route(dropped), ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, balance.StatusCode);
        Assert.Equal("true", Assert.Single(balance.Headers.GetValues(ResultHttpExtensions.TransientHeaderName)));
        Assert.Equal(new AccountReadModel(retained, 500), await ReadBalanceAsync(retainedClient, retained, ct));
        Assert.Equal(tail, await events.GetTailCursorAsync(area, ct));
    }
}
