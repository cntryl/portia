using System.Diagnostics;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>The registered data source exports Cassie telemetry beside the Portia sources.</summary>
    [Fact]
    public async Task ShouldExportCassieTelemetryGivenHostInstrumentation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var services = new ServiceCollection();
        List<Activity> spans = [];
        List<Metric> metrics = [];
        var settings = new CassieConnectionStringBuilder(database.Source.ConnectionString)
        {
            TraceContext = true,
            IncludeQueryText = true
        };
        _ = services.AddPortia().AddCassie(settings.ConnectionString, database.Checkpoints);
        _ = services.AddOpenTelemetry().WithPortia()
            .WithTracing(tracing => tracing.AddCassieInstrumentation().AddInMemoryExporter(spans))
            .WithMetrics(meter => meter.AddCassieInstrumentation().AddInMemoryExporter(metrics));
        await using var provider = services.BuildServiceProvider();
        var tracer = provider.GetRequiredService<TracerProvider>();
        var meter = provider.GetRequiredService<MeterProvider>();
        await using var repository =
            new AccountRepository(provider.GetRequiredService<CassieProjectionDatabase>(), database.Accounts);
        var identity = Identity("private-telemetry-identity");

        // Act
        var checkpoint = await repository.LoadCheckpointAsync(identity, ct);
        var flushed = tracer.ForceFlush() && meter.ForceFlush();

        // Assert
        Assert.True(flushed);
        Assert.Equal(ProjectionCheckpoint.Start, checkpoint);
        var query = Assert.Single(spans, span =>
            span.GetTagItem("db.collection.name") as string == database.Checkpoints &&
            span.GetTagItem("db.query.text") is string sql && sql.Contains("WHERE identity = ?", StringComparison.Ordinal));
        Assert.Equal("cassie", query.GetTagItem("db.system.name"));
        Assert.DoesNotContain(query.TagObjects, tag =>
            tag.Value is string value && value.Contains("private-telemetry-identity", StringComparison.Ordinal));
        Assert.Contains(metrics, metric => metric.Name == "db.client.operation.duration");
    }
}
