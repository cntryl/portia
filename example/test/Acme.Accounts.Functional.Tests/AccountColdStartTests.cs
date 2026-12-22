using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Acme.Accounts.Host.Mcp;
using Cntryl.Fitz;
using DotNet.Testcontainers.Builders;
using ModelContextProtocol.Client;

namespace Acme.Accounts.Functional.Tests;

/// <summary>Exercises Accounts process startup and recovery over retained Fitz state.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountColdStartTests(PortiaXunitFixture fixture, FitzTestFixture fitz)
{
    /// <summary>The same historical application can resume after changing only its Portia packages.</summary>
    [Fact]
    public async Task ShouldResumePostingGivenPackageOnlyUpgrade()
    {
        // Arrange
        var baseline = Environment.GetEnvironmentVariable("PORTIA_UPGRADE_BASELINE");
        var candidate = Environment.GetEnvironmentVariable("PORTIA_UPGRADE_CANDIDATE");
        var candidateVersion = Environment.GetEnvironmentVariable("PORTIA_UPGRADE_CANDIDATE_VERSION");
        Assert.SkipUnless(baseline is not null || candidate is not null || candidateVersion is not null,
            "Run with both package builds from the packed consumer workflow.");
        Assert.False(string.IsNullOrWhiteSpace(baseline));
        Assert.False(string.IsNullOrWhiteSpace(candidate));
        Assert.False(string.IsNullOrWhiteSpace(candidateVersion));
        Assert.NotEqual("0.24.10", candidateVersion);
        var (baselineApi, candidateApi) = CompareHosts(baseline!, candidate!, "Api", candidateVersion!);
        var (baselineWorker, candidateWorker) = CompareHosts(baseline!, candidate!, "Worker", candidateVersion!);
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId($"packed-upgrade-{Guid.NewGuid():N}");
        var account = Uuid.CreateVersion4();
        var original = Uuid.CreateVersion4();
        var additional = Uuid.CreateVersion4();
        var route = $"/tenants/{tenant.Value}/accounts/{account}";
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        var endpoint = new Uri(test.Settings["Fitz:Endpoint"]);

        using (var api = AccountProcess.Launch(baselineApi, endpoint, tenant.Value, web: true))
        using (var worker = AccountProcess.Launch(baselineWorker, endpoint, tenant.Value, web: false))
        using (var client = Authenticated(await api.Listening.Task.WaitAsync(TimeSpan.FromSeconds(20), ct), tenant.Value, account))
        {
            await WaitForStatusAsync(client, "/healthz", HttpStatusCode.OK, ct);
            using var opened = await client.PostAsync(route + "/open", null, ct);
            Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
            using var deposited = await PostDepositAsync(client, route, original, 500, ct);
            Assert.Equal(HttpStatusCode.NoContent, deposited.StatusCode);
            _ = await WaitForBalanceAsync(client, route, 500, ct);
        }

        // Act
        using var upgraded = AccountProcess.Launch(candidateApi, endpoint, tenant.Value, web: true);
        using var upgradedClient = Authenticated(await upgraded.Listening.Task.WaitAsync(TimeSpan.FromSeconds(20), ct), tenant.Value, account);
        await WaitForStatusAsync(upgradedClient, "/healthz", HttpStatusCode.OK, ct);
        var retained = await ReadBalanceAsync(upgradedClient, route, ct);
        using var replay = await PostDepositAsync(upgradedClient, route, original, 500, ct);
        using var newPosting = await PostDepositAsync(upgradedClient, route, additional, 125, ct);
        using var upgradedWorker = AccountProcess.Launch(candidateWorker, endpoint, tenant.Value, web: false);
        var balance = await WaitForBalanceAsync(upgradedClient, route, 625, ct);

        // Assert
        Assert.Equal(500, retained);
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, newPosting.StatusCode);
        Assert.Equal(625, balance);
        await using var provider = new FitzClient(new ClientConfig(endpoint));
        await provider.ConnectAsync(ct);
        var first = await provider.Stream.MetadataAsync(Transaction.StreamFor(tenant, original).ToString(), ct);
        var second = await provider.Stream.MetadataAsync(Transaction.StreamFor(tenant, additional).ToString(), ct);
        Assert.Equal(1UL, first.RecordCount);
        Assert.Equal(1UL, second.RecordCount);
    }

    static (string Baseline, string Candidate) CompareHosts(string baseline, string candidate, string role, string version)
    {
        var (original, originalPackages) = VerifiedHost(baseline, role, "0.24.10");
        var (upgraded, upgradedPackages) = VerifiedHost(candidate, role, version);
        var added = upgradedPackages.Except(originalPackages, StringComparer.Ordinal).ToArray();
        var removed = originalPackages.Except(upgradedPackages, StringComparer.Ordinal).ToArray();
        var output = TestContext.Current.TestOutputHelper!;
        output.WriteLine($"{role} baseline 0.24.10: {string.Join(", ", originalPackages)}");
        output.WriteLine($"{role} candidate {version}: {string.Join(", ", upgradedPackages)}");
        output.WriteLine($"{role} package IDs added: {string.Join(", ", added)}. Removed: {string.Join(", ", removed)}.");
        return (original, upgraded);
    }

    static (string Assembly, List<string> Packages) VerifiedHost(string root, string role, string expectedVersion)
    {
        var name = $"Acme.Accounts.Host.{role}";
        var project = Path.Combine(root, "example", "src", name);
        using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(project, "obj", "project.assets.json")));
        List<string> packages = [];

        foreach (var entry in assets.RootElement.GetProperty("libraries").EnumerateObject())
        {
            if (!entry.Name.StartsWith("Cntryl.Portia.", StringComparison.Ordinal))
                continue;

            Assert.Equal("package", entry.Value.GetProperty("type").GetString());
            Assert.EndsWith("/" + expectedVersion, entry.Name, StringComparison.Ordinal);
            packages.Add(entry.Name[..entry.Name.IndexOf('/', StringComparison.Ordinal)]);
        }

        Assert.NotEmpty(packages);
        packages.Sort(StringComparer.Ordinal);
        return (Path.Combine(project, "bin", "Release", "net11.0", name + ".dll"), packages);
    }

    static Task<HttpResponseMessage> PostDepositAsync(HttpClient client, string route, Uuid id, int cents, CancellationToken ct) =>
        client.PostAsJsonAsync(route + "/deposits", new { deposit_id = id.ToString(), amount_cents = cents }, ct);

    static ValueTask<long?> WaitForBalanceAsync(HttpClient client, string route, int cents, CancellationToken ct) =>
        PortiaTest.WaitForOutcomeAsync($"the packed account balance to reach {cents}",
            token => ReadBalanceAsync(client, route, token), balance => balance == cents, ct: ct);

    static async ValueTask<long?> ReadBalanceAsync(HttpClient client, string route, CancellationToken ct)
    {
        using var response = await client.GetAsync(route, ct);

        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            return null;

        _ = response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return body.RootElement.GetProperty("balance_cents").GetInt64();
    }

    /// <summary>Both web listeners answer probes while the Worker waits, then all three use the restored broker.</summary>
    [Fact]
    public async Task ShouldRecoverInTheSameProcessesGivenFitzStartsAfterAllAccountsHosts()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var fitzPort = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        // Deliberately track latest: a Fitz regression must fail this test.
        var image = Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") ?? "ghcr.io/cntryl/fitz:latest";
        await using var broker = new ContainerBuilder(image)
            .WithPortBinding(fitzPort, 4090)
            .WithCreateParameterModifier(settings =>
                settings.HostConfig!.PortBindings!["4090/tcp"][0].HostIP = IPAddress.Loopback.ToString())
            .WithEnvironment("OTEL_ENABLED", "false")
            .WithEnvironment("FITZ_ADMIN_AUTH_MODE", "open")
            .WithEnvironment("FITZ_AUTH_REQUIRED", "false")
            .WithEnvironment("FITZ_HTTP_PORT", "4090")
            .WithEnvironment("FITZ_STORAGE_MODE", "local")
            .WithEnvironment("FITZ_STORAGE_PATH", "/tmp/fitz")
            .WithEnvironment("FITZ_TCP_ENABLED", "false")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(4090))
            .Build();
        var tenant = $"cold-start-{Guid.NewGuid():N}";
        var account = Uuid.CreateVersion4();
        var route = $"/tenants/{tenant}/accounts/{account}";

        // Act
        using var api = AccountProcess.Launch<AccountsApi>(fitzPort, tenant, web: true);
        using var mcp = AccountProcess.Launch<AccountsMcp>(fitzPort, tenant, web: true);
        using var worker = AccountProcess.Launch<AccountsWorker>(fitzPort, tenant, web: false);
        using var apiHttp = new HttpClient { BaseAddress = await api.Listening.Task.WaitAsync(TimeSpan.FromSeconds(20), ct) };
        using var mcpHttp = new HttpClient { BaseAddress = await mcp.Listening.Task.WaitAsync(TimeSpan.FromSeconds(20), ct) };
        using var authorizedApi = Authenticated(apiHttp.BaseAddress, tenant, account);
        using var authorizedMcp = Authenticated(mcpHttp.BaseAddress, tenant, account);
        await worker.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        using var apiPending = await apiHttp.GetAsync("/healthz", ct);
        using var mcpPending = await mcpHttp.GetAsync("/healthz", ct);
        using var apiLive = await apiHttp.GetAsync("/livez", ct);
        using var mcpLive = await mcpHttp.GetAsync("/livez", ct);
        using var apiRejected = await authorizedApi.PostAsync(route + "/open", null, ct);
        using var apiReadRejected = await authorizedApi.GetAsync(route, ct);
        using var mcpRejected = await InitializeMcpAsync(authorizedMcp, ct);
        using var mcpAnonymous = await InitializeMcpAsync(mcpHttp, ct);
        var workerStartedEarly = worker.Ready.Task.IsCompleted;

        await broker.StartAsync(ct);
        await worker.Ready.Task.WaitAsync(TimeSpan.FromSeconds(40), ct);
        await WaitForStatusAsync(apiHttp, "/healthz", HttpStatusCode.OK, ct);
        await WaitForStatusAsync(mcpHttp, "/healthz", HttpStatusCode.OK, ct);

        using var opened = await authorizedApi.PostAsync(route + "/open", null, ct);
        await WaitForStatusAsync(authorizedApi, route, HttpStatusCode.OK, ct);
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(mcpHttp.BaseAddress, "/mcp")
        }, authorizedMcp, null), cancellationToken: ct);
        var balance = await client.CallToolAsync("accounts.get_account", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tenant"] = tenant,
            ["account_id"] = account.ToString()
        }, cancellationToken: ct);

        await broker.StopAsync(ct);
        await WaitForStatusAsync(apiHttp, "/healthz", HttpStatusCode.ServiceUnavailable, ct);
        await WaitForStatusAsync(mcpHttp, "/healthz", HttpStatusCode.ServiceUnavailable, ct);
        using var apiStillLive = await apiHttp.GetAsync("/livez", ct);
        using var mcpStillLive = await mcpHttp.GetAsync("/livez", ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, apiPending.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, mcpPending.StatusCode);
        Assert.Equal(HttpStatusCode.OK, apiLive.StatusCode);
        Assert.Equal(HttpStatusCode.OK, mcpLive.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, apiRejected.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, apiReadRejected.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, mcpRejected.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, mcpAnonymous.StatusCode);
        Assert.False(workerStartedEarly);
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.False(balance.IsError);
        Assert.Equal(0, balance.StructuredContent?.GetProperty("result").GetProperty("balance_cents").GetInt64());
        Assert.Equal(HttpStatusCode.OK, apiStillLive.StatusCode);
        Assert.Equal(HttpStatusCode.OK, mcpStillLive.StatusCode);
        Assert.False(worker.Exited);
    }

    static HttpClient Authenticated(Uri address, string tenant, Uuid account)
    {
        var http = new HttpClient { BaseAddress = address };
        http.DefaultRequestHeaders.Add("X-Demo-Tenant", tenant);
        http.DefaultRequestHeaders.Add("X-Demo-Account", account.ToString());
        return http;
    }

    static async Task<HttpResponseMessage> InitializeMcpAsync(HttpClient http, CancellationToken ct)
    {
        const string initial =
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"accounts-test","version":"1"}}}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(initial, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return await http.SendAsync(request, ct);
    }

    static async Task WaitForStatusAsync(HttpClient client, string path, HttpStatusCode expected, CancellationToken ct)
    {
        _ = await PortiaTest.WaitForOutcomeAsync(path, async token =>
        {
            using var response = await client.GetAsync(path, token);
            return response.StatusCode;
        }, status => status == expected, timeout: TimeSpan.FromSeconds(40), ct: ct);
    }

    sealed class AccountProcess : IDisposable
    {
        readonly Process _process;

        AccountProcess(ProcessStartInfo start)
        {
            _process = new Process { StartInfo = start, EnableRaisingEvents = true };
            _process.OutputDataReceived += Observe;
            _process.Exited += OnExit;
            _ = _process.Start();
            _process.BeginOutputReadLine();
        }

        internal TaskCompletionSource<Uri> Listening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Exited => _process.HasExited;

        internal static AccountProcess Launch<THost>(int fitzPort, string tenant, bool web) =>
            Launch(typeof(THost).Assembly.Location, new Uri($"ws://127.0.0.1:{fitzPort}/ws"), tenant, web);

        internal static AccountProcess Launch(string assembly, Uri endpoint, string tenant, bool web)
        {
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add(assembly);
            start.Environment["DOTNET_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_URLS"] = web ? "http://127.0.0.1:0" : string.Empty;
            start.Environment["Accounts__Tenant"] = tenant;
            start.Environment["Fitz__Endpoint"] = endpoint.AbsoluteUri;
            start.Environment["Fitz__ApplicationName"] = tenant;
            return new AccountProcess(start);
        }

        void Observe(object sender, DataReceivedEventArgs args)
        {
            const string listening = "Now listening on: ";

            if (args.Data is not { } line)
                return;


            var address = line.IndexOf(listening, StringComparison.Ordinal);

            if (address >= 0)
                Listening.TrySetResult(new Uri(line[(address + listening.Length)..]));


            if (line.Contains("Waiting for startup dependencies", StringComparison.Ordinal))
                Waiting.TrySetResult();

            if (line.Contains("Account projection worker started", StringComparison.Ordinal))
                Ready.TrySetResult();
        }

        void OnExit(object? sender, EventArgs args)
        {
            Listening.TrySetCanceled();
            Waiting.TrySetCanceled();
            Ready.TrySetCanceled();
        }

        public void Dispose()
        {
            _process.Exited -= OnExit;
            _process.OutputDataReceived -= Observe;

            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);

            _process.Dispose();
        }
    }
}
