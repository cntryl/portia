using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Cntryl.Portia;
using Cntryl.Portia.Testing;
using Cntryl.Portia.Testing.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

if (args.Length == 0 || args[0] == "graph")
    await Examples.RunAsync(graph: true);
if (args.Length == 0 || args[0] == "compliance")
    await Examples.RunAsync(graph: false);
if (args.Length == 0 || args[0] == "database")
    await Examples.RunDatabaseAsync();
if (args.Length > 0 && args[0] is not ("graph" or "compliance" or "database"))
    throw new ArgumentException("Choose graph, compliance, or database.");

static class Examples
{
    public static async Task RunAsync(bool graph)
    {
        await using var fixture = new ConsumerFixture(graph);
        await fixture.InitializeAsync();
        await using var test = await fixture.CreateTestAsync();
        var services = test.Services;
        var events = services.GetRequiredService<IEventStore>();

        if (graph)
        {
            await AppendAsync(events, "example", "directory", new ExampleEvent("relationship"));
        }
        else
        {
            await AppendAsync(events, "global", "rules", new ExampleEvent("global-rule"));
            await AppendAsync(events, "tenant-a", "cases", new ExampleEvent("same-case"));
            await AppendAsync(events, "tenant-b", "cases", new ExampleEvent("same-case"));
        }

        TenantId[] tenants = graph ? [] : [new("tenant-a"), new("tenant-b")];
        await test.WaitForProcessorsAsync(tenants);
        await using var source = new CassieDataSource(test.Endpoints.CassieConnectionString);
        await using var connection = await source.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = graph
            ? "SELECT COUNT(*) FROM GRAPH_TABLE (example_graph MATCH (a IS person) -[IS knows]-> (b IS person) COLUMNS (a.id AS source_id, b.id AS target_id)) AS g"
            : "SELECT COUNT(*) FROM example_rows";
        var count = Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);

        if (count != (graph ? 1 : 3))
            throw new InvalidOperationException($"Unexpected {(graph ? "graph" : "compliance")} projection count: {count}.");

        if (!graph)
        {
            command.CommandText = "SELECT COUNT(*) FROM example_rows WHERE value = 'same-case'";
            var tenantCount = Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);

            if (tenantCount != 2)
                throw new InvalidOperationException($"Expected one isolated case per tenant; found {tenantCount}.");
        }

        Console.WriteLine($"{(graph ? "Graph" : "Global and per-tenant")} packed consumer passed.");
    }

    public static async Task RunDatabaseAsync()
    {
        await using var fixture = new DatabaseFixture();
        await fixture.InitializeAsync();
        await using var first = await fixture.CreateDatabaseAsync();
        await using var second = await fixture.CreateDatabaseAsync();

        await using (var connection = await first.Services.GetRequiredService<CassieDataSource>().OpenConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO example_rows (id, value) VALUES ('a', 'first')";
            _ = await command.ExecuteNonQueryAsync();
        }

        await using (var connection = await second.Services.GetRequiredService<CassieDataSource>().OpenConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM example_rows";
            var count = Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);

            if (count != 0)
                throw new InvalidOperationException($"Expected an isolated database; found {count} rows.");
        }

        Console.WriteLine("Per-test database packed consumer passed.");
    }

    static async Task AppendAsync(IEventStore store, string realm, string area, ExampleEvent ev)
    {
        var id = Uuid.CreateVersion4();
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, 1, DateTimeOffset.UtcNow));
        await store.AppendAsync(new EventStreamAddress(realm, area, id.ToString()), 0, [ev]);
    }
}

sealed class ConsumerFixture(bool graph) : PortiaXunitFixture
{
    protected override void ConfigureHost(IHostBuilder builder, ManagedTestEndpoints endpoints) =>
        builder.ConfigureServices(services =>
        {
            var catalog = new DomainEventTypeCatalog().Register<ExampleEvent>(1, "example.event");
            var options = new JsonSerializerOptions { TypeInfoResolver = ExampleJsonContext.Default };
            services.AddSingleton<IDomainEventSerializer>(new JsonDomainEventSerializer(catalog, null, options));
            services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(new TenantId("tenant-a"), new TenantId("tenant-b")));
            var portia = services.AddPortia().AddCassie(endpoints.CassieConnectionString)
                .AddCassieSchema("example", InitializeAsync)
                .AddFitz(new ClientConfig(endpoints.FitzEndpoint), fitz =>
                    fitz.DisableRequestWorkers().UseFleet(new FleetRunOptions { MembershipSelector = "lease://example/members/*" }));

            if (graph)
                portia.AddCassieProjection<GraphProjector, GraphRepository>("graph", WorkloadScope.Global, "example");
            else
            {
                portia.AddCassieProjection<GlobalProjector, GlobalRepository>("global", WorkloadScope.Global, "example");
                portia.AddCassieProjection<TenantProjector, TenantRepository>("tenant", WorkloadScope.PerTenant, "example");
            }

            portia.AddWorkers();
        });

    internal static async ValueTask InitializeAsync(IServiceProvider services, CancellationToken ct)
    {
        var source = services.GetRequiredService<CassieDataSource>();
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        string[] definitions =
        [
            "CREATE TABLE example_rows (id TEXT PRIMARY KEY, value TEXT NOT NULL)",
            "CREATE TABLE example_people (id BIGINT PRIMARY KEY, name TEXT NOT NULL)",
            "CREATE TABLE example_links (id BIGINT PRIMARY KEY, source_id BIGINT NOT NULL, target_id BIGINT NOT NULL)",
            "CREATE PROPERTY GRAPH example_graph VERTEX TABLES (example_people AS person KEY (id) LABEL person PROPERTIES (id, name)) EDGE TABLES (example_links AS link KEY (id) SOURCE KEY (source_id) REFERENCES person (id) DESTINATION KEY (target_id) REFERENCES person (id) LABEL knows PROPERTIES (id))"
        ];

        foreach (var definition in definitions)
        {
            command.CommandText = definition;
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}

sealed record ExampleEvent(string Value) : DomainEvent;
[JsonSerializable(typeof(ExampleEvent))]
sealed partial class ExampleJsonContext : JsonSerializerContext;

abstract class ExampleRepository(CassieProjectionDatabase database, string name) : CassieProjectionRepository(database, name)
{
    public async ValueTask AddRowAsync(string value, CancellationToken ct)
    {
        await using var command = CreateCommand("INSERT INTO example_rows (id, value) VALUES (@id, @value)");
        command.Parameters.Add(new CassieParameter { ParameterName = "id", Value = CurrentProjectionKey + value });
        command.Parameters.Add(new CassieParameter { ParameterName = "value", Value = value });
        await command.ExecuteNonQueryAsync(ct);
    }
}
sealed class GlobalRepository(CassieProjectionDatabase db) : ExampleRepository(db, "global");
sealed class TenantRepository(CassieProjectionDatabase db) : ExampleRepository(db, "tenant");
sealed class GraphRepository(CassieProjectionDatabase db) : ExampleRepository(db, "graph")
{
    public async ValueTask AddGraphAsync(CancellationToken ct)
    {
        await using var command = CreateCommand("INSERT INTO example_people (id, name) VALUES (1, 'a'), (2, 'b')");
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "INSERT INTO example_links (id, source_id, target_id) VALUES (1, 1, 2)";
        await command.ExecuteNonQueryAsync(ct);
    }
}

sealed class GraphProjector(GraphRepository repository) : BatchProjector(repository, EventStreamPattern.ForPattern("example", "directory"), "graph")
{
    protected override async ValueTask<Result> ProjectBatchAsync(System.Collections.Generic.IReadOnlyList<DomainEventRecord> records, IProjectorContext context, CancellationToken ct)
    {
        await repository.AddGraphAsync(ct);
        return Result.Success;
    }
}
sealed class GlobalProjector(GlobalRepository repository) : BatchProjector(repository, EventStreamPattern.ForPattern("global", "rules"), "global")
{
    protected override async ValueTask<Result> ProjectBatchAsync(System.Collections.Generic.IReadOnlyList<DomainEventRecord> records, IProjectorContext context, CancellationToken ct)
    {
        foreach (var record in records)
            await repository.AddRowAsync(((ExampleEvent)record.Event).Value, ct);

        return Result.Success;
    }
}
sealed class TenantProjector(TenantRepository repository) : BatchProjector(repository, EventStreamPattern.ForTenant("cases"), "tenant")
{
    protected override async ValueTask<Result> ProjectBatchAsync(System.Collections.Generic.IReadOnlyList<DomainEventRecord> records, IProjectorContext context, CancellationToken ct)
    {
        foreach (var record in records)
            await repository.AddRowAsync(((ExampleEvent)record.Event).Value, ct);

        return Result.Success;
    }
}

sealed class DatabaseFixture : CassieXunitFixture
{
    protected override void ConfigureServices(IServiceCollection services, string connectionString) =>
        services.AddPortia().AddCassie(connectionString).AddCassieSchema("example", ConsumerFixture.InitializeAsync);
}
