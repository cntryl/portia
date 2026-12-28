using System.Collections.Generic;
using System.Net;
using System.Security.Claims;
using Acme.Accounts.Host.Mcp;
using Acme.Accounts.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Acme.Accounts.Functional.Tests;

/// <summary>Exercises replacement projections and source verification.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountProjectionTests(PortiaXunitFixture fixture, FitzTestFixture fitz, CassieTestFixture cassie)
    : AccountHostTest(fixture, fitz, cassie)
{
    /// <summary>A Fitz candidate reconstructs the same balance and evidence before API and MCP cutover.</summary>
    [Fact]
    public async Task ShouldVerifyBalanceAndEvidenceGivenFitzCandidateReplay()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var other = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
        await using var liveApi = await test.StartWebHostAsync<AccountsApi>("live-api", Settings, ct);
        using var liveClient = AuthenticatedClient(liveApi, account);
        using var otherClient = AuthenticatedClient(liveApi, other);
        using var opened = await OpenFundedAsync(liveClient, account, ct);
        using var openedOther = await OpenFundedAsync(otherClient, other, ct);
        using var posted = await DepositAsync(liveClient, account, 75, ct);
        using var postedOther = await DepositAsync(otherClient, other, 50, ct);
        using var postedAgain = await DepositAsync(liveClient, account, 25, ct);
        await using var liveWorker = await test.StartHostAsync<AccountsWorker>("live-worker", Settings, ct);
        _ = await WaitForBalanceAsync(liveClient, account, 600, ct);
        _ = await WaitForBalanceAsync(otherClient, other, 550, ct);
        var candidateOptions = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
            {
                ["Fitz:ApplicationName"] = "portia-accounts-candidate",
                ["Accounts:ProjectionGeneration"] = "candidate"
            }
        };
        await using var candidateApi = await test.StartWebHostAsync<AccountsApi>("candidate-api", candidateOptions, ct);
        using var candidateHttp = AuthenticatedClient(candidateApi, account);
        using var before = await candidateHttp.GetAsync(Route(account), ct);

        // Act
        await using var candidateWorker = await test.StartHostAsync<AccountsWorker>("candidate-worker", candidateOptions, ct);
        var balance = await WaitForBalanceAsync(candidateHttp, account, 600, ct);
        await using var mcpHost = await test.StartWebHostAsync<AccountsMcp>("candidate-mcp", candidateOptions, ct);
        using var mcpHttp = AuthenticatedClient(mcpHost, other);
        await using var mcp = await ConnectMcpAsync(mcpHttp, ct);
        var result = await mcp.CallToolAsync("accounts.get_account", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tenant"] = Tenant,
            ["account_id"] = other.ToString()
        }, cancellationToken: ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, before.StatusCode);
        Assert.Equal(new AccountReadModel(account, 600), balance);
        Assert.False(result.IsError);
        Assert.Equal(550, result.StructuredContent?.GetProperty("result").GetProperty("balance_cents").GetInt64());
        await using var liveScope = liveApi.Services.CreateAsyncScope();
        await using var candidateScope = candidateApi.Services.CreateAsyncScope();
        var live = liveScope.ServiceProvider.GetRequiredService<FitzAccountRepository>();
        var candidate = candidateScope.ServiceProvider.GetRequiredService<FitzAccountRepository>();
        var pattern = EventStreamPattern.ForPattern(Tenant, AccountsPortiaExtensions.StreamArea);
        var identity = new CheckpointIdentity(AccountsPortiaExtensions.ProjectorName, pattern);
        var candidateIdentity = new CheckpointIdentity(AccountsPortiaExtensions.ProjectorName, pattern, "candidate");
        var tail = await liveApi.Services.GetRequiredService<IDomainEventReader>().GetTailCursorAsync(pattern, ct);

        foreach (var id in new[] { account, other })
        {
            var liveSnapshot = (await live.ReadAsync(identity, id, ct)).Value;
            var candidateSnapshot = (await candidate.ReadAsync(candidateIdentity, id, ct)).Value;
            Assert.Equal(identity, liveSnapshot.Identity);
            Assert.Equal(candidateIdentity, candidateSnapshot.Identity);
            Assert.Equal(tail, candidateSnapshot.Checkpoint.Cursor);
            Assert.Equal(liveSnapshot.Checkpoint, candidateSnapshot.Checkpoint);
            Assert.Equal(liveSnapshot.Source, candidateSnapshot.Source);
            Assert.Equal(liveSnapshot.Model, candidateSnapshot.Model);
        }
    }

    /// <summary>A replacement read model stays unavailable until its own worker catches up.</summary>
    [Fact]
    public async Task ShouldServeCandidateBalanceGivenProvedCutover()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(AddFitzAndPostgresAsync, ct);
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
        var accounts = candidateScope.ServiceProvider.GetRequiredService<IAccountReadRepository>();
        var uninitializedSnapshot = await accounts.ReadWithFreshnessAsync(new TenantId(Tenant), account, ct);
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

        await using (var original = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct))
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

        await using var replacement = await Fixture.CreateTestAsync(Fitz.AddBrokerAsync, ct);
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
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountReadRepository>();
        var replacementTail = await scope.ServiceProvider.GetRequiredService<IDomainEventReader>().GetTailCursorAsync(pattern, ct);

        // Act
        using var balance = await replacementClient.GetAsync(Route(account), ct);
        var observation = await accounts.ReadWithFreshnessAsync(new TenantId(Tenant), account, ct);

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
}
