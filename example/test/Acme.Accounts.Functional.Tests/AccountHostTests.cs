using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Core.Features.Accounts.Models;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Acme.Accounts.Host.Mcp;
using Acme.Accounts.Quickstart;
using Acme.Accounts.Tests.Support;
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using Npgsql;

[assembly: AssemblyFixture(typeof(PortiaXunitFixture))]
[assembly: AssemblyFixture(typeof(FitzTestFixture))]
[assembly: AssemblyFixture(typeof(CassieTestFixture))]

namespace Acme.Accounts.Functional.Tests;

/// <summary>Exercises the Accounts API and Worker using real demo authentication and Fitz.</summary>
[Trait("Category", "DockerIntegration")]
public sealed partial class AccountHostTests(PortiaXunitFixture fixture, FitzTestFixture fitz, CassieTestFixture cassie)
{
    const string Tenant = "demo";
    static readonly PortiaHostOptions Settings = new()
    {
        Settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Accounts:Tenant"] = Tenant,
            ["Accounts:ShareBalanceReads"] = "true",
            ["Fitz:ApplicationName"] = "portia-accounts-tests"
        }
    };
    static readonly PortiaHostOptions CassieSettings = new()
    {
        Settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
        {
            ["Accounts:ProjectionProvider"] = "Cassie"
        }
    };

    /// <summary>The Fitz quickstart reports and settles a pending posting through its two executable roles.</summary>
    [Fact]
    public async Task ShouldSettlePendingPostingGivenQuickstartWorkerStarts()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var depositId = Uuid.CreateVersion4();
        var failOnce = 1;
        var apiOptions = new PortiaHostOptions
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
        var workerOptions = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
            {
                ["Accounts:Worker"] = "true"
            }
        };
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsQuickstart>("quickstart-api", apiOptions, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();
        var deposit = new { amount_cents = 500, deposit_id = depositId.ToString() };
        var postingRoute = Route(account) + $"/postings/{depositId}";

        // Act
        using var first = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);
        using var pending = await client.GetAsync(postingRoute, ct);
        using var unprojected = await client.GetAsync(Route(account), ct);
        var reader = api.Services.GetRequiredService<IDomainEventReader>();
        var stream = Transaction.StreamFor(new TenantId(Tenant), depositId);
        await using var worker = await test.StartHostAsync<AccountsQuickstart>("quickstart-worker", workerOptions, ct);
        _ = await PortiaTest.WaitForOutcomeAsync("the quickstart worker to settle the pending posting",
            token => reader.ReadRecordAsync(stream, 1, token), record => record?.Event is TransactionPosted, ct: ct);
        var balance = await WaitForBalanceAsync(client, account, 500, ct);
        using var confirmed = await client.GetAsync(postingRoute, ct);
        using var replay = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        using var problem = JsonDocument.Parse(await first.Content.ReadAsStringAsync(ct));
        Assert.Equal("urn:portia:problem:commit-outcome-unknown", problem.RootElement.GetProperty("type").GetString());
        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
        using var pendingBody = JsonDocument.Parse(await pending.Content.ReadAsStringAsync(ct));
        Assert.Equal((int)PostingState.Pending, pendingBody.RootElement.GetProperty("state").GetInt32());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unprojected.StatusCode);
        Assert.Equal("true", Assert.Single(unprojected.Headers.GetValues(ResultHttpExtensions.TransientHeaderName)));
        Assert.Equal(new AccountReadModel(account, 500), balance);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        using var confirmedBody = JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync(ct));
        Assert.Equal((int)PostingState.Accepted, confirmedBody.RootElement.GetProperty("state").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        await EventAssert.StreamAsync(reader, stream,
            [EventAssert.Expect<TransactionRequested>(),
                EventAssert.Expect<TransactionPosted>(posting => posting.AccountId == account && posting.AmountCents == 500)], ct);
        await EventAssert.StreamAsync(reader, BalancePeriod.StreamFor(new TenantId(Tenant), account, 0),
            [EventAssert.Expect<BalancePeriodOpened>(opening => opening.OpeningBalanceCents == 0),
                EventAssert.Expect<BalanceSettled>(settled =>
                    settled.TransactionId == depositId && settled.AmountCents == 500 && settled.Accepted)], ct);
    }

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

    /// <summary>The posting status route checks tenant and account access before returning a committed posting.</summary>
    [Fact]
    public async Task ShouldAuthorizePostingStatusGivenCommittedDeposit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var otherAccount = Uuid.CreateVersion4();
        var posting = Uuid.CreateVersion4();
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", Settings, ct);
        using var owner = AuthenticatedClient(api, account);
        using var other = AuthenticatedClient(api, otherAccount);
        using var opened = await OpenAsync(owner, account, ct);
        using var deposit = await owner.PostAsJsonAsync(Route(account) + "/deposits",
            new { amount_cents = 125, deposit_id = posting.ToString() }, ct);
        var path = Route(account) + $"/postings/{posting}";

        // Act
        using var found = await owner.GetAsync(path, ct);
        using var forbidden = await other.GetAsync(path, ct);
        using var missing = await other.GetAsync(Route(otherAccount) + $"/postings/{posting}", ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.True(deposit.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        using var body = JsonDocument.Parse(await found.Content.ReadAsStringAsync(ct));
        Assert.Equal(125, body.RootElement.GetProperty("amount_cents").GetInt64());
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    /// <summary>The HTTP writer uses the projected period after confirming its opening in Fitz.</summary>
    [Fact]
    public async Task ShouldPersistLedgerRouteGivenProjectedSuccessorPeriod()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var posting = Uuid.CreateVersion4();
        var routing = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(Settings.Settings!, StringComparer.Ordinal)
            {
                ["Accounts:UsePostingPeriodHint"] = "true"
            }
        };
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", routing, ct);
        using var client = AuthenticatedClient(api, account);
        using var opened = await OpenAsync(client, account, ct);
        _ = opened.EnsureSuccessStatusCode();

        for (var i = 0; i <= BalancePeriod.DecisionsPerPeriod; i++)
        {
            using var seed = await DepositAsync(client, account, 1, ct);
            _ = seed.EnsureSuccessStatusCode();
        }

        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct);
        _ = await WaitForBalanceAsync(client, account, BalancePeriod.DecisionsPerPeriod + 1, ct);

        // Act
        using var result = await client.PostAsJsonAsync(Route(account) + "/deposits",
            new { amount_cents = 125, deposit_id = posting.ToString() }, ct);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
        var events = api.Services.GetRequiredService<IDomainEventReader>();
        await EventAssert.StreamAsync(events, Transaction.StreamFor(new TenantId(Tenant), posting),
            [EventAssert.Expect<TransactionRequested>(intent => intent.StartPeriod == 1),
                EventAssert.Expect<TransactionPosted>(posted => posted.AmountCents == 125)], ct);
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
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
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
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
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

    /// <summary>Two authorized queries can share the database read and still verify their evidence independently.</summary>
    [Fact]
    public async Task ShouldVerifyForEachCallerGivenOneSharedSnapshotLoad()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await fixture.CreateTestAsync(AddFitzAndPostgresAsync, ct);
        var database = test.GetResource<PostgresTestDatabase>();
        var settings = PostgresSettings(database.ConnectionString);
        var options = new PortiaHostOptions
        {
            Settings = settings.Settings,
            ConfigureServices = services => services.AddSingleton<IDomainEventReader>(static scope =>
                new BalanceEvidenceCounter(scope.GetRequiredService<IEventStore>()))
        };
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", settings, ct);
        using var client = AuthenticatedClient(api, account);
        using var outsider = AuthenticatedClient(api, Uuid.CreateVersion4());
        using var opened = await OpenFundedAsync(client, account, ct);
        _ = await WaitForBalanceAsync(client, account, 500, ct);
        var evidence = (BalanceEvidenceCounter)api.Services.GetRequiredService<IDomainEventReader>();
        var before = evidence.ExactReads;
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("LOCK TABLE account_ledger_balance IN ACCESS EXCLUSIVE MODE", connection, transaction);
        _ = await command.ExecuteNonQueryAsync(ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.read_cache.operation")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        metrics.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var (key, value) in tags)
            {
                if (key == "portia.operation" && value is "miss")
                    _ = started.TrySetResult();

                if (key == "portia.operation" && value is "shared-load")
                    _ = joined.TrySetResult();
            }
        });
        metrics.Start();

        // Act
        var firstRead = client.GetAsync(Route(account), ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var secondRead = client.GetAsync(Route(account), ct);
        await joined.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        using var denied = await outsider.GetAsync(Route(account), ct);
        await transaction.CommitAsync(ct);
        using var first = await firstRead;
        using var second = await secondRead;

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(4, evidence.ExactReads - before);
    }

    sealed class BalanceEvidenceCounter(IDomainEventReader inner) : IDomainEventReader
    {
        int _exactReads;

        internal int ExactReads => Volatile.Read(ref _exactReads);

        public ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _exactReads);
            return inner.ReadRecordAsync(stream, offset, ct);
        }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            inner.ReadAsync(stream, fromOffset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            inner.ReadAsync(pattern, cursor, ct);
    }

    /// <summary>A Fitz candidate reconstructs the same balance and evidence before API and MCP cutover.</summary>
    [Fact]
    public async Task ShouldVerifyBalanceAndEvidenceGivenFitzCandidateReplay()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var other = Uuid.CreateVersion4();
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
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
        await using var test = await fixture.CreateTestAsync(useCassie ? AddFitzAndCassieAsync : fitz.AddBrokerAsync, ct);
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

    /// <summary>Both entry points expose the same authorized paging query over committed Cassie balances.</summary>
    [Fact]
    public async Task ShouldPageBalancesAcrossHttpAndMcpGivenHostedCassieProjection()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var first = Uuid.CreateVersion4();
        var second = Uuid.CreateVersion4();
        await using var test = await fixture.CreateTestAsync(AddFitzAndCassieAsync, ct);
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
        await using var test = await fixture.CreateTestAsync(AddFitzAndCassieAsync, ct);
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
        await using var test = await fixture.CreateTestAsync(AddFitzAndCassieAsync, ct);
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

    /// <summary>Reports an unknown commit and recognizes the original deposit ID on retry.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldExposeUnknownOutcomeAndCreditOnceGivenDepositRetryAfterCommit(bool workerRecovers)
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
        var reader = api.Services.GetRequiredService<IDomainEventReader>();
        var stream = Transaction.StreamFor(new TenantId(Tenant), depositId);

        // Act
        using var first = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);

        if (workerRecovers)
        {
            await using var worker = await test.StartHostAsync<AccountsWorker>("worker", Settings, ct);
            _ = await PortiaTest.WaitForOutcomeAsync("the posting worker to reconcile the committed intent",
                token => reader.ReadRecordAsync(stream, 1, token), record => record?.Event is TransactionPosted, ct: ct);
        }

        using var replay = await client.PostAsJsonAsync(Route(account) + "/deposits", deposit, ct);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        Assert.False(first.Headers.Contains(ResultHttpExtensions.TransientHeaderName));
        using var problem = JsonDocument.Parse(await first.Content.ReadAsStringAsync(ct));
        Assert.Equal("urn:portia:problem:commit-outcome-unknown", problem.RootElement.GetProperty("type").GetString());
        Assert.DoesNotContain("secret stream address", problem.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        await EventAssert.StreamAsync(reader, stream,
            [EventAssert.Expect<TransactionRequested>(),
                EventAssert.Expect<TransactionPosted>(posting => posting.AccountId == account && posting.AmountCents == 125)], ct);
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

    async ValueTask AddFitzAndCassieAsync(TestResources resources, CancellationToken ct)
    {
        await fitz.AddBrokerAsync(resources, ct);
        await cassie.AddDatabaseAsync(resources, ct);
    }

    static ValueTask<AccountReadModel?> WaitForBalanceAsync(HttpClient client, Uuid account, long cents, CancellationToken ct) =>
        PortiaTest.WaitForOutcomeAsync($"account {account} balance to reach {cents} cents",
            token => ReadBalanceAsync(client, account, token), balance => balance?.BalanceCents == cents, ct: ct);

    // A balance appears with its settlement event, before the projection has passed the transaction's closing
    // event. Until then a new withdrawal is refused as stale, so a client repeats the same request.
    static async ValueTask<HttpResponseMessage> WithdrawWhenFreshAsync<T>(HttpClient client, Uuid account, T withdrawal, CancellationToken ct) =>
        (await PortiaTest.WaitForOutcomeAsync($"account {account} projection to catch up with its events",
            async token => await client.PostAsJsonAsync(Route(account) + "/withdrawals", withdrawal, token),
            static response => response.StatusCode != HttpStatusCode.ServiceUnavailable, ct: ct))!;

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
