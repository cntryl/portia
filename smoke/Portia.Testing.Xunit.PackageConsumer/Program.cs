using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Cntryl.Cassie.Connection;
using Cntryl.Portia;
using Cntryl.Portia.Testing;
using Example.App;
using Microsoft.Extensions.DependencyInjection;

string[] cases = ["graph", "compliance", "http", "database"];

if (args.Length > 0 && Array.IndexOf(cases, args[0]) < 0)
    throw new ArgumentException("Choose graph, compliance, http, or database.");

await using var fixture = new PortiaXunitFixture();

if (args.Length == 0 || args[0] == "graph")
    await Examples.RunProcessorsAsync(fixture, graph: true);
if (args.Length == 0 || args[0] == "compliance")
    await Examples.RunProcessorsAsync(fixture, graph: false);
if (args.Length == 0 || args[0] == "http")
    await Examples.RunHttpAsync(fixture);
if (args.Length == 0 || args[0] == "database")
    await Examples.RunDatabaseAsync(fixture);

static class Examples
{
    public static async Task RunProcessorsAsync(PortiaXunitFixture fixture, bool graph)
    {
        await using var test = await fixture.CreateTestAsync(new PortiaTestOptions { Cassie = PortiaTestCassie.Database });
        await using var worker = await test.StartHostAsync<Example.App.Program>("worker",
            new PortiaHostOptions { Settings = new Dictionary<string, string> { ["Example:Graph"] = graph ? "true" : "false" } });
        var events = worker.Services.GetRequiredService<IEventStore>();

        if (graph)
        {
            await ExampleEvents.AppendAsync(events, "example", "directory", new ExampleEvent("relationship"));
        }
        else
        {
            await ExampleEvents.AppendAsync(events, "global", "rules", new ExampleEvent("global-rule"));
            await ExampleEvents.AppendAsync(events, "tenant-a", "cases", new ExampleEvent("same-case"));
            await ExampleEvents.AppendAsync(events, "tenant-b", "cases", new ExampleEvent("same-case"));
        }

        if (graph)
        {
            await worker.WaitForProcessorAsync(new WorkloadIdentity("graph"));
        }
        else
        {
            await worker.WaitForProcessorAsync(new WorkloadIdentity("global"));
            await worker.WaitForProcessorAsync(new WorkloadIdentity("tenant", new TenantId("tenant-a")));
            await worker.WaitForProcessorAsync(new WorkloadIdentity("tenant", new TenantId("tenant-b")));
        }

        await using var source = new CassieDataSource(test.Endpoints.CassieConnectionString!);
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

    public static async Task RunHttpAsync(PortiaXunitFixture fixture)
    {
        await using var test = await fixture.CreateTestAsync(new PortiaTestOptions { Cassie = PortiaTestCassie.Database });
        await using var api = await test.StartWebHostAsync<Example.App.Program>("api");
        using var anonymous = api.CreateClient();
        using var ada = await api.CreateClientAsAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ada")])), "Example");

        using var rejected = await anonymous.PostAsync("/tenants/tenant-a/cases", null);
        using var accepted = await ada.PostAsync("/tenants/tenant-a/cases", null);
        await api.WaitForProcessorAsync(new WorkloadIdentity("tenant", new TenantId("tenant-a")));
        var count = await ada.GetStringAsync("/cases/count");

        if (rejected.StatusCode != HttpStatusCode.Unauthorized || accepted.StatusCode != HttpStatusCode.Accepted || count != "1")
        {
            throw new InvalidOperationException(
                $"Unexpected HTTP results: anonymous {rejected.StatusCode}, user {accepted.StatusCode}, projected {count}.");
        }

        Console.WriteLine("HTTP packed consumer passed.");
    }

    public static async Task RunDatabaseAsync(PortiaXunitFixture fixture)
    {
        await using var first = await fixture.CreateDatabaseAsync(ConfigureSchema);
        await using var second = await fixture.CreateDatabaseAsync(ConfigureSchema);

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

        var name = new CassieConnectionStringBuilder(first.ConnectionString).Database;
        await first.DisposeAsync();
        var admin = new CassieConnectionStringBuilder(second.ConnectionString) { Database = "postgres" }.ConnectionString;
        await using var catalog = new CassieDataSource(admin);
        await using var adminConnection = await catalog.OpenConnectionAsync();
        await using var lookup = adminConnection.CreateCommand();
        lookup.CommandText = "SELECT COUNT(*) FROM pg_database WHERE datname = '" + name + "'";

        if (Convert.ToInt64(await lookup.ExecuteScalarAsync(), CultureInfo.InvariantCulture) != 0)
            throw new InvalidOperationException("The graph database still exists after disposal.");

        Console.WriteLine("Per-test database initialization and graph cleanup passed.");
    }

    static void ConfigureSchema(PortiaBuilder builder) =>
        builder.AddCassieSchema("example", ExampleSchema.InitializeAsync);
}
