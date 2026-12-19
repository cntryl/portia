using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Acme.Accounts.Host.Mcp;
using DotNet.Testcontainers.Builders;
using ModelContextProtocol.Client;

namespace Acme.Accounts.Functional.Tests;

/// <summary>Exercises the three Accounts executables through a complete Fitz outage and recovery.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountColdStartTests
{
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

        internal static AccountProcess Launch<THost>(int fitzPort, string tenant, bool web)
        {
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add(typeof(THost).Assembly.Location);
            start.Environment["DOTNET_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_URLS"] = web ? "http://127.0.0.1:0" : string.Empty;
            start.Environment["Accounts__Tenant"] = tenant;
            start.Environment["Fitz__Endpoint"] = $"ws://127.0.0.1:{fitzPort}/ws";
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
