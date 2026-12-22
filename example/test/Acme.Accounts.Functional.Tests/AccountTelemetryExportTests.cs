using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Cntryl.Fitz;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Acme.Accounts.Functional.Tests;

/// <summary>Verifies the OTLP data a real collector receives from the Accounts API and Worker processes.</summary>
[Trait("Category", "DockerIntegration")]
public sealed partial class AccountTelemetryExportTests(PortiaXunitFixture fixture, FitzTestFixture fitz)
{
    const string ApiService = "portia.accounts.api";
    const string WorkerService = "portia.accounts.worker";
    const string CallerTraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    const string CallerSpanId = "00f067aa0ba902b7";

    /// <summary>
    ///     Export intervals exceed the test, so everything the collector holds was flushed by stopping the hosts.
    /// </summary>
    [Fact]
    public async Task ShouldExportTracesMetricsAndOutcomeLogGivenApiAndWorkerStopGracefully()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId($"otlp-{Guid.NewGuid():N}");
        var account = Uuid.CreateVersion4();
        var deposit = Uuid.CreateVersion4();
        var route = $"/tenants/{tenant.Value}/accounts/{account}";
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        var broker = new Uri(test.Settings["Fitz:Endpoint"]);
        await using var collector = Collector();
        await collector.StartAsync(ct);
        var otlp = new Uri($"http://127.0.0.1:{collector.GetMappedPublicPort(4317)}");
        using var api = HostProcess.Launch<AccountsApi>(broker, tenant.Value, otlp, web: true);
        using var client = new HttpClient { BaseAddress = await api.Listening.Task.WaitAsync(TimeSpan.FromSeconds(20), ct) };
        client.DefaultRequestHeaders.Add("X-Demo-Tenant", tenant.Value);
        client.DefaultRequestHeaders.Add("X-Demo-Account", account.ToString());
        _ = await PortiaTest.WaitForOutcomeAsync("the API to become ready", async token =>
        {
            using var probe = await client.GetAsync("/healthz", token);
            return probe.StatusCode;
        }, status => status == HttpStatusCode.OK, timeout: TimeSpan.FromSeconds(40), ct: ct);
        using var opened = await client.PostAsync(route + "/open", null, ct);
        using var command = new HttpRequestMessage(HttpMethod.Post, route + "/deposits")
        {
            Content = JsonContent.Create(new { deposit_id = deposit.ToString(), amount_cents = 500 })
        };
        command.Headers.Add("traceparent", $"00-{CallerTraceId}-{CallerSpanId}-01");
        await using var provider = new FitzClient(new ClientConfig(broker));
        await provider.ConnectAsync(ct);
        var reconciliation = new FitzKvCheckpointStore(provider.Kv, "kv://portia/accounts/reconciliation");
        var reconciled = new CheckpointIdentity("ReconcilePosting",
            EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea));

        // Act
        using var deposited = await client.SendAsync(command, ct);
        using var worker = HostProcess.Launch<AccountsWorker>(broker, tenant.Value, otlp, web: false);
        _ = await PortiaTest.WaitForOutcomeAsync("the worker to project the deposit", async token =>
        {
            using var balance = await client.GetAsync(route, token);
            return balance.IsSuccessStatusCode ? await balance.Content.ReadAsStringAsync(token) : string.Empty;
        }, body => body.Contains("\"balance_cents\":500", StringComparison.Ordinal), timeout: TimeSpan.FromSeconds(40), ct: ct);
        _ = await PortiaTest.WaitForOutcomeAsync("the worker's reactor to checkpoint the posting",
            token => reconciliation.LoadAsync(reconciled, token), checkpoint => checkpoint.Cursor != EventCursor.Start,
            timeout: TimeSpan.FromSeconds(40), ct: ct);
        var beforeStop = await ReceivedAsync(collector, ct);
        var apiExit = await api.StopAsync(ct);
        var workerExit = await worker.StopAsync(ct);
        var received = await PortiaTest.WaitForOutcomeAsync("the collector to receive both hosts' flushed signals",
            token => new ValueTask<Telemetry>(ReceivedAsync(collector, token)), IsComplete,
            timeout: TimeSpan.FromSeconds(20), ct: ct);

        // Assert
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deposited.StatusCode);
        Assert.Equal(0, apiExit);
        Assert.Equal(0, workerExit);
        Assert.Empty(beforeStop.Spans);
        Assert.Empty(beforeStop.Points);
        Assert.Empty(beforeStop.Logs);
        AssertTraces(received);
        AssertMetrics(received, tenant.Value, account.ToString(), deposit.ToString());
        AssertOutcomeLog(received);
    }

    static void AssertTraces(Telemetry received)
    {
        // HTTP: the caller's context parents the server span, which parents one execute span.
        var server = Assert.Single(received.Spans, span => span.Service == ApiService && span.ParentId == CallerSpanId);
        Assert.Equal(CallerTraceId, server.TraceId);
        var request = Assert.Single(received.Spans, span =>
            span.Service == ApiService && span.TraceId == CallerTraceId && span.Name == "portia.request.execute");
        Assert.Equal(server.SpanId, request.ParentId);
        Assert.Equal("http", request.Attributes["portia.transport.name"]);
        Assert.Equal("success", request.Attributes["portia.outcome"]);

        // The worker's batch starts its own trace, linked to the API request that recorded the event.
        var reaction = Assert.Single(received.Spans, IsReaction);
        var batch = Assert.Single(received.Spans, span => span.SpanId == reaction.ParentId);
        Assert.Equal(WorkerService, batch.Service);
        Assert.Equal("portia.processor.batch ReconcilePosting", batch.Name);
        Assert.Empty(batch.ParentId);
        Assert.NotEqual(CallerTraceId, batch.TraceId);
        Assert.Equal(batch.TraceId, reaction.TraceId);
        Assert.Contains(CallerTraceId, batch.LinkedTraces);
        Assert.Equal("success", batch.Attributes["portia.outcome"]);
        Assert.Equal("success", reaction.Attributes["portia.outcome"]);
        Assert.NotEqual(request.Attributes["portia.request.name"], reaction.Attributes["portia.request.name"]);
        Assert.Contains(received.Spans, span => span.TraceId == reaction.TraceId && span.ParentId == reaction.SpanId &&
            span.Name == $"portia.aggregate.load {nameof(Transaction)}");
    }

    static void AssertMetrics(Telemetry received, params string[] identifiers)
    {
        AssertDimensions(received, ApiService, "portia.request.duration",
            "portia.outcome", "portia.request.name", "portia.transport.name");
        AssertDimensions(received, ApiService, "portia.event_store.operation.duration",
            "portia.operation", "portia.outcome", "portia.scope");
        AssertDimensions(received, WorkerService, "portia.processor.batch.duration",
            "portia.component.name", "portia.outcome", "portia.runner.name");
        AssertDimensions(received, WorkerService, "portia.processor.event.count",
            "portia.component.name", "portia.runner.name");
        AssertDimensions(received, WorkerService, "portia.workload.active", "portia.component.name", "portia.scope");
        Assert.Superset(new HashSet<string>(["AccountProjector", "ReconcilePosting"], StringComparer.Ordinal),
            received.Points.Where(point => point.Metric == "portia.processor.event.count")
                .Select(point => point.Attributes["portia.component.name"]).ToHashSet(StringComparer.Ordinal));
        string[] forbidden = [.. identifiers, "accounts-demo-user", "accounts.example.test"];
        Assert.DoesNotContain(received.Points.Where(point => point.Metric.StartsWith("portia.", StringComparison.Ordinal))
                .SelectMany(point => point.Attributes.Values),
            value => forbidden.Any(identifier => value.Contains(identifier, StringComparison.OrdinalIgnoreCase)));
    }

    static void AssertDimensions(Telemetry received, string service, string metric, params string[] keys)
    {
        var points = received.Points.Where(point => point.Service == service && point.Metric == metric).ToArray();
        Assert.NotEmpty(points);
        Assert.All(points, point => Assert.Equal(keys, point.Attributes.Keys.Order(StringComparer.Ordinal)));
    }

    static void AssertOutcomeLog(Telemetry received)
    {
        // Portia is silent on routine success; the deposit's outcome record is the host's request log.
        var outcome = Assert.Single(received.Logs, IsDepositOutcome);
        Assert.Equal(ApiService, outcome.Service);
        Assert.Equal("204", outcome.Attributes["StatusCode"]);
        Assert.Equal("POST", outcome.Attributes["Method"]);
    }

    static bool IsReaction(Span span) => span.Service == WorkerService && span.Name == "portia.request.execute" &&
        span.Attributes.GetValueOrDefault("portia.transport.name") == "local";

    static bool IsDepositOutcome(Log log) => log.TraceId == CallerTraceId &&
        log.Category == "Microsoft.AspNetCore.Hosting.Diagnostics" && log.Attributes.ContainsKey("StatusCode");

    static bool IsComplete(Telemetry received) =>
        received.Spans.Any(span => span.ParentId == CallerSpanId) && received.Spans.Any(IsReaction) &&
        received.Points.Any(point => point.Service == ApiService && point.Metric == "portia.request.duration") &&
        received.Points.Any(point => point.Service == WorkerService && point.Metric == "portia.processor.event.count") &&
        received.Logs.Any(IsDepositOutcome);

    // The sample's receiver configuration, with its pipelines redirected to OTLP JSON lines on stdout.
    static IContainer Collector()
    {
        var image = ImagePattern().Match(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "compose.yaml"))).Value;
        return new ContainerBuilder(image)
            .WithResourceMapping(new FileInfo(Path.Combine(AppContext.BaseDirectory, "collector.yaml")),
                new FileInfo("/etc/otelcol/config.yaml"))
            .WithCommand("--config=/etc/otelcol/config.yaml",
                "--config=yaml:exporters::file::path: /dev/stdout",
                "--config=yaml:service::pipelines::traces::exporters: [file]",
                "--config=yaml:service::pipelines::metrics::exporters: [file]",
                "--config=yaml:service::pipelines::logs::exporters: [file]")
            // The image's default user cannot reopen the container's stdout pipe.
            .WithCreateParameterModifier(settings => settings.User = "0")
            .WithPortBinding(4317, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Everything is ready"))
            .Build();
    }

    [GeneratedRegex(@"otel/opentelemetry-collector:\S+@sha256:[0-9a-f]{64}")]
    private static partial Regex ImagePattern();

    static async Task<Telemetry> ReceivedAsync(IContainer collector, CancellationToken ct)
    {
        var (stdout, _) = await collector.GetLogsAsync(timestampsEnabled: false, ct: ct);
        var received = new Telemetry([], [], []);

        // A line without its terminator is still being written.
        foreach (var line in stdout.Split('\n')[..^1])
        {
            using var document = JsonDocument.Parse(line);

            foreach (var (resource, scope) in Scopes(document.RootElement, "resourceSpans", "scopeSpans"))
            {
                foreach (var span in Items(scope, "spans"))
                {
                    received.Spans.Add(new Span(resource, Text(span, "name"), Text(span, "traceId"), Text(span, "spanId"),
                        Text(span, "parentSpanId"), [.. Items(span, "links").Select(link => Text(link, "traceId"))],
                        Attributes(span)));
                }
            }

            foreach (var (resource, scope) in Scopes(document.RootElement, "resourceMetrics", "scopeMetrics"))
            {
                foreach (var metric in Items(scope, "metrics"))
                {
                    foreach (var data in metric.EnumerateObject().Where(member => member.Value.ValueKind == JsonValueKind.Object))
                    {
                        foreach (var point in Items(data.Value, "dataPoints"))
                            received.Points.Add(new Point(resource, Text(metric, "name"), Attributes(point)));
                    }
                }
            }

            foreach (var (resource, scope) in Scopes(document.RootElement, "resourceLogs", "scopeLogs"))
            {
                foreach (var log in Items(scope, "logRecords"))
                {
                    received.Logs.Add(new Log(resource, Text(scope.GetProperty("scope"), "name"), Text(log, "traceId"),
                        Attributes(log)));
                }
            }
        }

        return received;
    }

    static IEnumerable<(string Service, JsonElement Scope)> Scopes(JsonElement root, string resources, string scopes) =>
        from resource in Items(root, resources)
        let service = Attributes(resource.GetProperty("resource"))["service.name"]
        from scope in Items(resource, scopes)
        select (service, scope);

    static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        element.TryGetProperty(name, out var array) ? array.EnumerateArray() : Enumerable.Empty<JsonElement>();

    static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ToString() : string.Empty;

    static Dictionary<string, string> Attributes(JsonElement element) => Items(element, "attributes").ToDictionary(
        attribute => Text(attribute, "key"),
        attribute => attribute.GetProperty("value").EnumerateObject().Select(value => value.Value.ToString()).FirstOrDefault() ?? string.Empty,
        StringComparer.Ordinal);

    sealed record Telemetry(List<Span> Spans, List<Point> Points, List<Log> Logs)
    {
        public override string ToString() => $"{Spans.Count} spans, {Points.Count} metric points, {Logs.Count} logs";
    }

    sealed record Span(
        string Service,
        string Name,
        string TraceId,
        string SpanId,
        string ParentId,
        string[] LinkedTraces,
        Dictionary<string, string> Attributes
    );

    sealed record Point(string Service, string Metric, Dictionary<string, string> Attributes);

    sealed record Log(string Service, string Category, string TraceId, Dictionary<string, string> Attributes);

    sealed class HostProcess : IDisposable
    {
        readonly Process _process;
        readonly ConcurrentQueue<string> _output = new();

        HostProcess(ProcessStartInfo start)
        {
            _process = new Process { StartInfo = start, EnableRaisingEvents = true };
            _process.OutputDataReceived += (_, args) => Observe(args.Data);
            _process.Exited += (_, _) => Listening.TrySetException(
                new InvalidOperationException("The host exited early.\n" + string.Join('\n', _output)));
            _ = _process.Start();
            _process.BeginOutputReadLine();
        }

        internal TaskCompletionSource<Uri> Listening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal static HostProcess Launch<THost>(Uri broker, string tenant, Uri otlp, bool web)
        {
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add(typeof(THost).Assembly.Location);

            foreach (var inherited in start.Environment.Keys.Where(key => key.StartsWith("OTEL_", StringComparison.Ordinal)).ToArray())
                _ = start.Environment.Remove(inherited);

            start.Environment["DOTNET_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ASPNETCORE_URLS"] = web ? "http://127.0.0.1:0" : string.Empty;
            start.Environment["Accounts__Tenant"] = tenant;
            start.Environment["Fitz__Endpoint"] = broker.AbsoluteUri;
            start.Environment["Fitz__ApplicationName"] = tenant;
            start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = otlp.AbsoluteUri;
            start.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "grpc";
            start.Environment["OTEL_BSP_SCHEDULE_DELAY"] = "600000";
            start.Environment["OTEL_BLRP_SCHEDULE_DELAY"] = "600000";
            start.Environment["OTEL_METRIC_EXPORT_INTERVAL"] = "600000";
            return new HostProcess(start);
        }

        internal async Task<int> StopAsync(CancellationToken ct)
        {
            _ = _process.SafeHandle.Signal(PosixSignal.SIGTERM);
            await _process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(40), ct);
            return _process.ExitCode;
        }

        void Observe(string? line)
        {
            const string listening = "Now listening on: ";

            if (line is null)
                return;

            _output.Enqueue(line);
            var address = line.IndexOf(listening, StringComparison.Ordinal);

            if (address >= 0)
                _ = Listening.TrySetResult(new Uri(line[(address + listening.Length)..]));
        }

        public void Dispose()
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);

            _process.Dispose();
        }
    }
}
