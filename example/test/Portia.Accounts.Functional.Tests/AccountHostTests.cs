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
using Npgsql;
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
        var balance = await WaitForBalanceAsync(client, account, 500, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, before.StatusCode);
        Assert.Equal("true", Assert.Single(before.Headers.GetValues(ResultHttpExtensions.TransientHeaderName)));
        Assert.NotNull(balance);
        Assert.Equal(account, balance.AccountId);
        Assert.Equal(500, balance.BalanceCents);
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

        // Act
        using var result = await client.GetAsync(Route(account), ct);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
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
        using var opened = await OpenAsync(client, account, ct);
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
        Assert.Equal(HttpStatusCode.ServiceUnavailable, before.StatusCode);
        Assert.Equal(625, after?.BalanceCents);
    }

    /// <summary>Reads an unchanged account while the same tenant has unprojected work.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldServeUnchangedBalanceGivenAnotherAccountHasAnUnprojectedDeposit(bool usePostgres)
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
        using var first = await OpenAsync(unchangedClient, unchanged, ct);
        _ = first.EnsureSuccessStatusCode();
        using var second = await OpenAsync(changedClient, changed, ct);
        _ = second.EnsureSuccessStatusCode();
        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", workerOptions, ct))
        {
            _ = await WaitForBalanceAsync(unchangedClient, unchanged, 500, ct);
            _ = await WaitForBalanceAsync(changedClient, changed, 500, ct);
        }

        using var deposited = await DepositAsync(changedClient, changed, 125, ct);
        _ = deposited.EnsureSuccessStatusCode();

        // Act
        using var fresh = await unchangedClient.GetAsync(Route(unchanged), ct);
        using var behind = await changedClient.GetAsync(Route(changed), ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.Equal(new AccountReadModel(unchanged, 500),
            await fresh.Content.ReadFromJsonAsync(AccountsJsonContext.Default.AccountReadModel, ct));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, behind.StatusCode);
    }

    /// <summary>Reports an unknown commit and recognizes the original deposit ID on retry.</summary>
    [Fact]
    public async Task ShouldExposeUnknownOutcomeAndCreditOnceGivenDepositRetryAfterCommit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var depositId = Uuid.CreateVersion4().ToString();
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
                    () => Interlocked.Exchange(ref failOnce, 0) == 1));
            }
        };
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();
        var deposit = new { amount_cents = 125, deposit_id = depositId };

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
        var deposits = new List<FundsDeposited>();

        await foreach (var record in reader.ReadAsync(new EventStreamAddress(Tenant, AccountFeature.StreamArea,
                           account.ToString()), 0, ct))
        {
            if (record.Event is FundsDeposited committed)
                deposits.Add(committed);
        }

        Assert.Equal(125, Assert.Single(deposits).AmountCents);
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
        using var opened = await OpenAsync(client, account, ct);
        _ = await WaitForBalanceAsync(client, account, 500, ct);
        var candidateApiOptions = PostgresSettings(await database.CreateReadOnlyConnectionStringAsync(ct), "replacement");
        await using var candidateApi = await test.StartWebHostAsync<AccountsApi>("candidate-api", candidateApiOptions, ct);
        using var candidateClient = AuthenticatedClient(candidateApi, account);
        using var uninitialized = await candidateClient.GetAsync(Route(account), ct);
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
            token => bus.SendAsync(new GetProcessorStatus(AccountFeature.ProjectorName, Tenant), actor, token),
            result => result.IsSuccess && result.Value.Progress?.IsCaughtUp == true, ct: ct);
        var balance = await WaitForBalanceAsync(candidateClient, account, 500, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, uninitialized.StatusCode);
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

        await using (var original = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct))
        {
            await using var api = await original.StartWebHostAsync<AccountsApi>("api", apiOptions, ct);
            await using var worker = await original.StartHostAsync<AccountsWorker>("worker", workerOptions, ct);
            using var client = AuthenticatedClient(api, account);
            using var opened = await OpenAsync(client, account, ct);
            _ = opened.EnsureSuccessStatusCode();
            using var deposit = await DepositAsync(client, account, 125, ct);
            _ = deposit.EnsureSuccessStatusCode();
            _ = await WaitForBalanceAsync(client, account, 625, ct);
        }

        await using var replacement = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var replacementApi = await replacement.StartWebHostAsync<AccountsApi>("api", apiOptions, ct);
        using var replacementClient = AuthenticatedClient(replacementApi, account);
        using var replacementOpened = await OpenAsync(replacementClient, account, ct);
        _ = replacementOpened.EnsureSuccessStatusCode();

        if (sameLength)
        {
            using var deposit = await DepositAsync(replacementClient, account, 25, ct);
            _ = deposit.EnsureSuccessStatusCode();
        }

        // Act
        using var balance = await replacementClient.GetAsync(Route(account), ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, balance.StatusCode);
        Assert.Equal("true", Assert.Single(balance.Headers.GetValues(ResultHttpExtensions.TransientHeaderName)));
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
        using var first = await OpenAsync(droppedClient, dropped, ct);
        _ = first.EnsureSuccessStatusCode();
        using var second = await OpenAsync(retainedClient, retained, ct);
        _ = second.EnsureSuccessStatusCode();

        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct))
        {
            _ = await WaitForBalanceAsync(droppedClient, dropped, 500, ct);
            _ = await WaitForBalanceAsync(retainedClient, retained, 500, ct);
        }

        var area = EventStreamPattern.ForPattern(Tenant, AccountFeature.StreamArea);
        var events = api.Services.GetRequiredService<IDomainEventReader>();
        var tail = await events.GetTailCursorAsync(area, ct);
        var stream = new EventStreamAddress(Tenant, AccountFeature.StreamArea, dropped.ToString());
        await api.Services.GetRequiredService<IStreamClient>().DropAsync(stream.ToString(), StreamCommitMode.Sync, ct);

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
        client.PostAsJsonAsync(Route(account) + "/open",
            new { initial_balance_cents = 500 }, ct);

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

    sealed class UnconfirmedDepositWriter(IAggregateWriter writer, Func<bool> shouldFail) : IAggregateWriter
    {
        public async ValueTask SaveAsync<TAggregate>(TAggregate aggregate, IExecutionContext context, CancellationToken ct)
            where TAggregate : Aggregate
        {
            await writer.SaveAsync(aggregate, context, ct);

            if (context is IRequestContext<DepositFunds> && shouldFail())
                throw new EventStreamCommitUnknownException("secret stream address", new IOException());
        }
    }
}
