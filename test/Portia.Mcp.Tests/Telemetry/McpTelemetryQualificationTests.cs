using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Cntryl.Portia.Tests;

[Collection("MCP HTTP integration")]
public sealed class McpTelemetryQualificationTests
{
    [Theory]
    [InlineData("tool", false, false)]
    [InlineData("resource", false, false)]
    [InlineData("prompt", false, false)]
    [InlineData("tool", true, false)]
    [InlineData("resource", true, false)]
    [InlineData("prompt", true, false)]
    [InlineData("tool", true, true)]
    [InlineData("resource", true, true)]
    [InlineData("prompt", true, true)]
    public async Task ShouldExportBoundedCorrelatedSignalsGivenEveryPrimitive(
        string primitive,
        bool fails,
        bool cancellationException
    )
    {
        // Arrange
        var exportedActivities = new ExportedTelemetry<Activity>();
        var exportedMetrics = new ExportedTelemetry<Metric>();
        var exportedLogs = new ExportedTelemetry<LogRecord>();
        var failure = new TelemetryFailure(cancellationException);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(failure);
        _ = builder.Services.AddOpenTelemetry().WithPortia()
            .WithTracing(tracing => tracing.SetSampler(new AlwaysOnSampler()).AddInMemoryExporter(exportedActivities))
            .WithMetrics(meter => meter.AddInMemoryExporter(exportedMetrics))
            .WithLogging(logging => logging.AddInMemoryExporter(exportedLogs));
        _ = builder.Services.AddPortia().AddRequestHandler<ReadTelemetryHandler>()
            .AddMcpTool<ReadTelemetry>()
            .AddMcpResource<ReadTelemetry, string>("telemetry://read/{fail}",
                values => new ReadTelemetry(bool.Parse(values["fail"])),
                options =>
                {
                    options.Authenticated();
                    options.AsText("text/plain", value => value);
                })
            .AddMcpPrompt<ReadTelemetry, string>("telemetry-read",
                values => new ReadTelemetry(bool.Parse(values["fail"])),
                value => [new McpPromptMessage("user", value)],
                options =>
                {
                    options.Authenticated();
                    options.Required("fail");
                })
            .AddMcpHttp();
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            context.User =
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "telemetry-actor")], "test"));
            return next(context);
        });
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp")
        }, app.GetTestClient());
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            if (primitive == "tool")
            {
                var result = await client.CallToolAsync("telemetry.read",
                    new Dictionary<string, object?> { ["fail"] = fails }, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal(fails, result.IsError == true);

                if (fails)
                    Assert.Null(result.StructuredContent);
            }
            else if (primitive == "resource")
            {
                _ = await client.ReadResourceAsync($"telemetry://read/{fails}", cancellationToken: TestContext.Current.CancellationToken);
            }
            else
            {
                _ = await client.GetPromptAsync("telemetry-read",
                    new Dictionary<string, object?> { ["fail"] = fails.ToString() }, cancellationToken: TestContext.Current.CancellationToken);
            }
        });
        // Stop every producer, then assert against snapshots: exporters may still append on other threads.
        await client.DisposeAsync();
        await app.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        if (fails && primitive != "tool")
        {
            Assert.NotNull(error);
            Assert.DoesNotContain("sensitive", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(error);
        }

        Assert.True(app.Services.GetRequiredService<TracerProvider>().ForceFlush());
        Assert.True(app.Services.GetRequiredService<MeterProvider>().ForceFlush());
        Assert.True(app.Services.GetRequiredService<LoggerProvider>().ForceFlush());
        var activities = exportedActivities.Snapshot();
        var metrics = exportedMetrics.Snapshot();
        var logs = exportedLogs.Snapshot();
        var process = Assert.Single(activities,
            activity => activity.OperationName == PortiaTelemetry.ProcessActivityName);
        var execute = Assert.Single(activities,
            activity => activity.OperationName == PortiaTelemetry.ExecuteActivityName);
        Assert.Equal(2, activities.Length);
        Assert.Equal(process.SpanId, execute.ParentSpanId);
        Assert.Equal(process.TraceId, execute.TraceId);

        foreach (var activity in activities)
        {
            Assert.Equal(fails ? "fault" : "success", activity.GetTagItem("portia.outcome"));
            Assert.DoesNotContain(activity.TagObjects, tag => Equals(tag.Value, "telemetry-actor")
                                                              || Equals(tag.Value, $"telemetry://read/{fails}"));
        }


        var duration = Assert.Single(metrics, metric => metric.Name == "portia.request.duration");
        var durationCount = 0;

        foreach (ref readonly var point in duration.GetMetricPoints())
        {
            durationCount++;
            Assert.Equal(1, point.GetHistogramCount());
            var tags = new List<KeyValuePair<string, object?>>();

            foreach (var tag in point.Tags)
                tags.Add(tag);

            Assert.Equal(fails ? "fault" : "success",
                Assert.Single(tags, tag => tag.Key == "portia.outcome").Value);
            Assert.Equal(3, point.Tags.Count);
        }


        Assert.Equal(1, durationCount);

        if (fails)
        {
            var fault = Assert.Single(logs, log => log.EventId.Id == 1002);
            Assert.Equal(process.TraceId, fault.TraceId);
            Assert.Equal(process.SpanId, fault.SpanId);
            Assert.Same(failure.Exception, fault.Exception);
            Assert.Contains(metrics, metric => metric.Name == "portia.worker.failure");
        }
        else
        {
            Assert.DoesNotContain(logs, log => log.EventId.Id == 1002);
        }
    }

    [Theory]
    [InlineData("resource", "Resource unavailable.")]
    [InlineData("prompt", "Prompt unavailable.")]
    public async Task ShouldSanitizeMcpExceptionsGivenPrimitiveDelegatesThatThrow(string primitive, string safeMessage)
    {
        // Arrange
        var resourceFailure = new McpException("sensitive resource projection failure");
        var promptFailure = new McpException("sensitive prompt render failure");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia().AddRequestHandler<ReadTelemetryHandler>()
            .AddMcpResource<ReadTelemetry, string>("telemetry://projection",
                _ => new ReadTelemetry(false),
                options =>
                {
                    options.Public();
                    options.AsText("text/plain", _ => throw resourceFailure);
                })
            .AddMcpPrompt<ReadTelemetry, string>("telemetry-render", _ => new ReadTelemetry(false),
                _ => throw promptFailure, options => options.Public())
            .AddMcpHttp();
        await using var app = builder.Build();
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp")
        }, app.GetTestClient());
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            if (primitive == "resource")
                _ = await client.ReadResourceAsync("telemetry://projection", cancellationToken: TestContext.Current.CancellationToken);
            else
                _ = await client.GetPromptAsync("telemetry-render", cancellationToken: TestContext.Current.CancellationToken);
        });

        // Assert
        Assert.NotNull(error);
        Assert.Contains(safeMessage, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A thread-safe exporter target whose contents are read through snapshots.</summary>
    sealed class ExportedTelemetry<T> : ICollection<T>
    {
        readonly List<T> _items = [];
        readonly Lock _gate = new();

        public int Count
        {
            get
            {
                lock (_gate)
                    return _items.Count;
            }
        }

        public bool IsReadOnly => false;

        public T[] Snapshot()
        {
            lock (_gate)
                return [.. _items];
        }

        public void Add(T item)
        {
            lock (_gate)
                _items.Add(item);
        }

        public void Clear()
        {
            lock (_gate)
                _items.Clear();
        }

        public bool Contains(T item)
        {
            lock (_gate)
                return _items.Contains(item);
        }

        public void CopyTo(T[] array, int arrayIndex)
        {
            lock (_gate)
                _items.CopyTo(array, arrayIndex);
        }

        public bool Remove(T item)
        {
            lock (_gate)
                return _items.Remove(item);
        }

        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Snapshot()).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class TelemetryFailure(bool cancellationException = false)
    {
        public Exception Exception { get; } = cancellationException
            ? new OperationCanceledException("sensitive unrequested cancellation")
            : new IOException("sensitive operator detail");
    }

    /// <summary>Reads data or raises an unexpected failure for transport telemetry qualification.</summary>
    [Discriminator("telemetry.read")]
    public sealed record ReadTelemetry(bool Fail) : IRequest<string>, ICallable;

    public sealed class ReadTelemetryHandler(TelemetryFailure failure) : IRequestHandler<ReadTelemetry, string>
    {
        public ValueTask<Result<string>> HandleAsync(IRequestContext<ReadTelemetry> context, CancellationToken ct) =>
            context.Request.Fail
                ? ValueTask.FromException<Result<string>>(failure.Exception)
                : ValueTask.FromResult(Result<string>.Success("ok"));
    }
}

[JsonSerializable(typeof(McpTelemetryQualificationTests.ReadTelemetry))]
sealed partial class McpTelemetryJsonContext : JsonSerializerContext;
