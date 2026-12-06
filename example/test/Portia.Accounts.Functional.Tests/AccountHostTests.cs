using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Npgsql;
using Portia.Accounts.Common.Features.Transactions.Commands;
using Portia.Accounts.Common.Features.Transactions.Events;
using Portia.Accounts.Core.Features.Transactions.Aggregates;
using Portia.Accounts.Host.Mcp;
using Portia.Accounts.Tests.Support;

[assembly: AssemblyFixture(typeof(PortiaXunitFixture))]
[assembly: AssemblyFixture(typeof(FitzTestFixture))]

namespace Portia.Accounts.Functional.Tests;

/// <summary>Exercises the Accounts API and Worker using real demo authentication and Fitz.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountHostTests(PortiaXunitFixture fixture, FitzTestFixture fitz)
{
    const string Tenant = "demo";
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
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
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

    /// <summary>A conditional GET revalidates the balance and preserves request admission and errors.</summary>
    [Fact]
    public async Task ShouldReturnBodylessNotModifiedGivenMatchingVerifiedBalance()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var pending = Uuid.CreateVersion4();
        var missing = Uuid.CreateVersion4();
        var options = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
            {
                ["Accounts:BalanceConditionalRequests"] = "true",
                ["Accounts:ShareBalanceReads"] = "true"
            }
        };
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var client = AuthenticatedClient(api, account);
        using var pendingClient = AuthenticatedClient(api, pending);
        using var missingClient = AuthenticatedClient(api, missing);
        using var opened = await OpenFundedAsync(client, account, ct);
        using var pendingOpening = await OpenAsync(pendingClient, pending, ct);
        using var beforeProjection = await ConditionalAsync(pendingClient, pending, "*", ct);
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", options, ct);
        _ = await WaitForBalanceAsync(client, account, 500, ct);
        using var initial = await client.GetAsync(Route(account), ct);
        var initialTag = initial.Headers.ETag?.Tag ?? "\"missing\"";

        // Act
        using var unchanged = await ConditionalAsync(client, account, $"\"other\", {initialTag}", ct);
        using var forbidden = await ConditionalAsync(missingClient, account, "*", ct);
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
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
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

    /// <summary>A new withdrawal requires a caught-up balance and replay confirms an existing posting.</summary>
    [Fact]
    public async Task ShouldRequireFreshBalanceGivenNewProjectionBasedWithdrawal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var first = Uuid.CreateVersion4().ToString();
        var second = new { withdrawal_id = Uuid.CreateVersion4().ToString(), amount_cents = 75 };
        var route = Route(account) + "/withdrawals";
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenFundedAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();

        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct))
            _ = await WaitForBalanceAsync(client, account, 500, ct);

        // Act
        using var projected = await client.PostAsJsonAsync(route, new { withdrawal_id = first, amount_cents = 125 }, ct);
        using var replay = await client.PostAsJsonAsync(route, new { withdrawal_id = first, amount_cents = 125 }, ct);
        using var stale = await client.PostAsJsonAsync(route, second, ct);
        await using var restarted = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct);
        _ = await WaitForBalanceAsync(client, account, 375, ct);
        using var caughtUp = await client.PostAsJsonAsync(route, second, ct);
        var balance = await WaitForBalanceAsync(client, account, 300, ct);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, projected.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, stale.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, caughtUp.StatusCode);
        Assert.Equal(new AccountReadModel(account, 300), balance);
    }

    /// <summary>An empty source and an empty projection can answer a missing-account query.</summary>
    [Fact]
    public async Task ShouldReturnNotFoundGivenEmptyCaughtUpProjection()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var client = AuthenticatedClient(api, account);
        await using var scope = api.Services.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IFreshness<AccountLookup, AccountReadModel?>>();

        // Act
        using var result = await client.GetAsync(Route(account), ct);
        var observation = await accounts.ObserveAsync(new AccountLookup(new TenantId(Tenant), account), ct);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.True(observation.IsSuccess);
        Assert.Null(observation.Value.Model);
        Assert.Equal(ProjectionFreshnessStatus.CaughtUp, observation.Value.Freshness.Status);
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
        await using var test = await fixture.CreateTestAsync(usePostgres ? AddFitzAndPostgresAsync : fitz.AddBrokerAsync, ct);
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
        await using var test = await fixture.CreateTestAsync(usePostgres ? AddFitzAndPostgresAsync : fitz.AddBrokerAsync, ct);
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
        var accounts = scope.ServiceProvider.GetRequiredService<IFreshness<AccountLookup, AccountReadModel?>>();
        var lookup = new AccountLookup(new TenantId(Tenant), unchanged);

        // Act
        var observation = await accounts.ObserveAsync(lookup, ct);
        using var fresh = await unchangedClient.GetAsync(Route(unchanged), ct);
        using var behind = await changedClient.GetAsync(Route(changed), ct);
        await using var restarted = await test.StartHostAsync<AccountsWorker>("worker", workerOptions, ct);
        var caughtUp = await PortiaTest.WaitForOutcomeAsync("the account projection to catch up",
            token => accounts.ObserveAsync(lookup, token),
            result => result.IsSuccess && result.Value.Freshness.Status == ProjectionFreshnessStatus.CaughtUp, ct: ct);

        // Assert
        Assert.Same(scope.ServiceProvider.GetRequiredService<IAccountReadRepository>(), accounts);
        Assert.True(observation.IsSuccess);
        Assert.Equal(new AccountReadModel(unchanged, 500), observation.Value.Model);
        Assert.Equal(ProjectionFreshnessStatus.Behind, observation.Value.Freshness.Status);
        Assert.Equal(1UL, observation.Value.Freshness.PendingEvents);
        Assert.Equal(1UL, observation.Value.Freshness.PendingEventsLowerBound);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.Equal(new AccountReadModel(unchanged, 500),
            await fresh.Content.ReadFromJsonAsync(AccountsJsonContext.Default.AccountReadModel, ct));
        Assert.Equal(HttpStatusCode.OK, behind.StatusCode);
        Assert.Equal(new AccountReadModel(changed, 500),
            await behind.Content.ReadFromJsonAsync(AccountsJsonContext.Default.AccountReadModel, ct));
        Assert.Equal(observation.Value.Model, caughtUp.Value.Model);
        Assert.Equal(0UL, caughtUp.Value.Freshness.PendingEvents);
    }

    /// <summary>Reports an unknown commit and recognizes the original deposit ID on retry.</summary>
    [Fact]
    public async Task ShouldExposeUnknownOutcomeAndCreditOnceGivenDepositRetryAfterCommit()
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
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenFundedAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();
        var deposit = new { amount_cents = 125, deposit_id = depositId.ToString() };

        // Act
        using var first = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);
        using var replay = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        Assert.False(first.Headers.Contains(ResultHttpExtensions.TransientHeaderName));
        using var problem = JsonDocument.Parse(await first.Content.ReadAsStringAsync(ct));
        Assert.Equal("urn:portia:problem:commit-outcome-unknown", problem.RootElement.GetProperty("type").GetString());
        Assert.DoesNotContain("secret stream address", problem.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        var reader = api.Services.GetRequiredService<IDomainEventReader>();
        var stream = Transaction.StreamFor(new TenantId(Tenant), depositId);
        var posting = Assert.IsType<TransactionPosted>((await reader.ReadRecordAsync(stream, 0, ct))?.Event);
        Assert.Equal(125, posting.AmountCents);
        Assert.Null(await reader.ReadRecordAsync(stream, 1, ct));
    }

    /// <summary>A replacement read model stays unavailable until its own worker catches up.</summary>
    [Fact]
    public async Task ShouldServeCandidateBalanceGivenProvedCutover()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await fixture.CreateTestAsync(AddFitzAndPostgresAsync, ct);
        var database = test.GetResource<PostgresTestDatabase>();
        await using var liveApi = await test.StartWebHostAsync<AccountsApi>("live-api", Settings, ct);
        await using var live = await test.StartHostAsync<AccountsWorker>("live-worker", Settings, ct);
        using var client = AuthenticatedClient(liveApi, account);
        using var opened = await OpenFundedAsync(client, account, ct);
        _ = await WaitForBalanceAsync(client, account, 500, ct);
        var candidateApiOptions = PostgresSettings(await database.CreateReadOnlyConnectionStringAsync(ct), "replacement");
        await using var candidateApi = await test.StartWebHostAsync<AccountsApi>("candidate-api", candidateApiOptions, ct);
        using var candidateClient = AuthenticatedClient(candidateApi, account);
        using var uninitialized = await candidateClient.GetAsync(Route(account), ct);
        await using var candidateScope = candidateApi.Services.CreateAsyncScope();
        var accounts = candidateScope.ServiceProvider.GetRequiredService<IFreshness<AccountLookup, AccountReadModel?>>();
        var uninitializedSnapshot = await accounts.ObserveAsync(new AccountLookup(new TenantId(Tenant), account), ct);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgresAccountRepository.InitializeAsync(source, ct);
        using var behind = await candidateClient.GetAsync(Route(account), ct);
        const string operatorRole = "accounts-operator";
        var candidateSettings = PostgresSettings(database.ConnectionString, "replacement", "portia-accounts-cutover").Settings!;
        var candidateOptions = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(candidateSettings, StringComparer.Ordinal)
            {
                ["PORTIA_SYSTEM_ADMIN_ROLE"] = operatorRole
            }
        };
        var actor = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "cutover-operator"), new Claim(ClaimTypes.Role, operatorRole)], "test"));

        // Act
        await using var candidate = await test.StartHostAsync<AccountsWorker>("candidate-worker", candidateOptions, ct);
        await using var scope = candidate.Services.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var status = await PortiaTest.WaitForOutcomeAsync("the replacement tenant projection to catch up",
            token => bus.SendAsync(new GetProcessorStatus(AccountsPortiaExtensions.ProjectorName, Tenant), actor, token),
            result => result.IsSuccess && result.Value.Progress?.IsCaughtUp == true, ct: ct);
        var balance = await WaitForBalanceAsync(candidateClient, account, 500, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, uninitialized.StatusCode);
        Assert.False(uninitializedSnapshot.IsSuccess);
        Assert.Equal("The selected balance projection has not been initialized.", uninitializedSnapshot.Error.Message);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, behind.StatusCode);
        Assert.True(status.Value.Progress?.IsCaughtUp);
        Assert.Equal(new AccountReadModel(account, 500), balance);
        Assert.Equal(balance, await ReadBalanceAsync(client, account, ct));
    }

    /// <summary>A different event history cannot reuse the old balance even at the same source position.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRefuseStaleBalanceGivenReplacedEventSource(bool sameLength)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var database = await PostgresTestDatabase.StartAsync(ct);
        var apiOptions = PostgresSettings(await database.CreateReadOnlyConnectionStringAsync(ct));
        var workerOptions = PostgresSettings(database.ConnectionString);
        var pattern = EventStreamPattern.ForPattern(Tenant, AccountsPortiaExtensions.StreamArea);
        EventCursor originalTail;

        await using (var original = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct))
        {
            await using var api = await original.StartWebHostAsync<AccountsApi>("api", apiOptions, ct);
            await using var worker = await original.StartHostAsync<AccountsWorker>("worker", workerOptions, ct);
            using var client = AuthenticatedClient(api, account);
            using var opened = await OpenFundedAsync(client, account, ct);
            _ = opened.EnsureSuccessStatusCode();
            using var deposit = await DepositAsync(client, account, 125, ct);
            _ = deposit.EnsureSuccessStatusCode();
            _ = await WaitForBalanceAsync(client, account, 625, ct);
            originalTail = await api.Services.GetRequiredService<IDomainEventReader>().GetTailCursorAsync(pattern, ct);
        }

        await using var replacement = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var replacementApi = await replacement.StartWebHostAsync<AccountsApi>("api", apiOptions, ct);
        using var replacementClient = AuthenticatedClient(replacementApi, account);
        using var replacementOpened = await OpenFundedAsync(replacementClient, account, ct);
        _ = replacementOpened.EnsureSuccessStatusCode();

        if (sameLength)
        {
            using var deposit = await DepositAsync(replacementClient, account, 25, ct);
            _ = deposit.EnsureSuccessStatusCode();
        }

        await using var scope = replacementApi.Services.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IFreshness<AccountLookup, AccountReadModel?>>();
        var replacementTail = await scope.ServiceProvider.GetRequiredService<IDomainEventReader>().GetTailCursorAsync(pattern, ct);

        // Act
        using var balance = await replacementClient.GetAsync(Route(account), ct);
        var observation = await accounts.ObserveAsync(new AccountLookup(new TenantId(Tenant), account), ct);

        // Assert
        Assert.Equal(sameLength, originalTail == replacementTail);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, balance.StatusCode);
        Assert.Equal("true", Assert.Single(balance.Headers.GetValues(ResultHttpExtensions.TransientHeaderName)));
        Assert.True(observation.IsSuccess);
        Assert.Equal(new AccountReadModel(account, 625), observation.Value.Model);
        Assert.Equal(ProjectionFreshnessStatus.Unknown, observation.Value.Freshness.Status);
        Assert.Null(observation.Value.Freshness.PendingEvents);
        Assert.Null(observation.Value.Freshness.PendingEventsLowerBound);
    }

    /// <summary>Dropping an account's stream invalidates its balance even when another account owns the area tail.</summary>
    [Fact]
    public async Task ShouldRefuseBalanceGivenOnlyItsResourceWasDropped()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var dropped = Uuid.CreateVersion4();
        var retained = Uuid.CreateVersion4();
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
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

    /// <summary>Rejects a signed-in principal without a grant for the destination account.</summary>
    [Fact]
    public async Task ShouldDenyOpenGivenGrantForDifferentAccount()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var otherAccount = AuthenticatedClient(api, Uuid.CreateVersion4());

        // Act
        using var denied = await OpenAsync(otherAccount, Uuid.CreateVersion4(), ct);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    async ValueTask AddFitzAndPostgresAsync(TestResources resources, CancellationToken ct)
    {
        await fitz.AddBrokerAsync(resources, ct);
        _ = resources.Own(await PostgresTestDatabase.StartAsync(ct));
    }

    static ValueTask<AccountReadModel?> WaitForBalanceAsync(HttpClient client, Uuid account, long cents, CancellationToken ct) =>
        PortiaTest.WaitForOutcomeAsync($"account {account} balance to reach {cents} cents",
            token => ReadBalanceAsync(client, account, token), balance => balance?.BalanceCents == cents, ct: ct);

    static async ValueTask<AccountReadModel?> ReadBalanceAsync(HttpClient client, Uuid account, CancellationToken ct)
    {
        using var response = await client.GetAsync(Route(account), ct);

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable)
            return null;

        _ = response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(AccountsJsonContext.Default.AccountReadModel, ct);
    }

    static string Route(Uuid account) => $"/tenants/{Tenant}/accounts/{account}";

    static PortiaHostOptions PostgresSettings(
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

    static Task<HttpResponseMessage> OpenAsync(HttpClient client, Uuid account, CancellationToken ct) =>
        client.PostAsync(Route(account) + "/open", null, ct);

    static async Task<HttpResponseMessage> OpenFundedAsync(HttpClient client, Uuid account, CancellationToken ct)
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

    static Task<HttpResponseMessage> DepositAsync(HttpClient client, Uuid account, long cents, CancellationToken ct) =>
        client.PostAsJsonAsync(Route(account) + "/deposits",
            new { amount_cents = cents, deposit_id = Uuid.CreateVersion4().ToString() }, ct);

    static HttpClient AuthenticatedClient(PortiaTestHost api, Uuid account)
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Add("X-Demo-Tenant", Tenant);
        client.DefaultRequestHeaders.Add("X-Demo-Account", account.ToString());
        return client;
    }

    static Task<McpClient> ConnectMcpAsync(HttpClient client, CancellationToken ct)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp")
        }, client, null);
        return McpClient.CreateAsync(transport, cancellationToken: ct);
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
