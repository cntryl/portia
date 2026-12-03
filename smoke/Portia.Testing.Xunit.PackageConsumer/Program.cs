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

if (args.Length == 0 || args[0] == "graph")
    await Examples.RunProcessorsAsync(graph: true);
if (args.Length == 0 || args[0] == "compliance")
    await Examples.RunProcessorsAsync(graph: false);
if (args.Length == 0 || args[0] == "http")
    await Examples.RunHttpAsync();
if (args.Length == 0 || args[0] == "database")
    await Examples.RunDatabaseAsync();

static class Examples
{
    public static async Task RunProcessorsAsync(bool graph)
    {
        await using var fixture = new AppFixture(graph);
        await fixture.InitializeAsync();
        await using var test = await fixture.CreateTestAsync();
        var events = test.Services.GetRequiredService<IEventStore>();

        if (graph)
            await ExampleEvents.AppendAsync(events, "example", "directory", new ExampleEvent("relationship"));
        else
        {
            await ExampleEvents.AppendAsync(events, "global", "rules", new ExampleEvent("global-rule"));
            await ExampleEvents.AppendAsync(events, "tenant-a", "cases", new ExampleEvent("same-case"));
            await ExampleEvents.AppendAsync(events, "tenant-b", "cases", new ExampleEvent("same-case"));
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

    public static async Task RunHttpAsync()
    {
        await using var fixture = new WebFixture();
        await fixture.InitializeAsync();
        await using var test = await fixture.CreateTestAsync();
        using var anonymous = test.CreateClient();
        using var ada = test.CreateClient(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ada")])));

        using var rejected = await anonymous.PostAsync("/tenants/tenant-a/cases", null);
        using var accepted = await ada.PostAsync("/tenants/tenant-a/cases", null);
        await test.WaitForProcessorsAsync([new TenantId("tenant-a")]);
        var count = await ada.GetStringAsync("/cases/count");

        if (rejected.StatusCode != HttpStatusCode.Unauthorized || accepted.StatusCode != HttpStatusCode.Accepted || count != "1")
            throw new InvalidOperationException(
                $"Unexpected HTTP results: anonymous {rejected.StatusCode}, user {accepted.StatusCode}, projected {count}.");

        Console.WriteLine("HTTP packed consumer passed.");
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

    internal static Dictionary<string, string> Settings(ManagedTestEndpoints endpoints, bool graph) => new()
    {
        ["ConnectionStrings:Cassie"] = endpoints.CassieConnectionString,
        ["Fitz:Endpoint"] = endpoints.FitzEndpoint.ToString(),
        ["Example:Graph"] = graph ? "true" : "false"
    };
}

sealed class AppFixture(bool graph) : PortiaXunitFixture<Example.App.Program>
{
    protected override IReadOnlyDictionary<string, string> GetSettings(ManagedTestEndpoints endpoints) => Examples.Settings(endpoints, graph);
}

sealed class WebFixture : PortiaWebXunitFixture<Example.App.Program>
{
    protected override IReadOnlyDictionary<string, string> GetSettings(ManagedTestEndpoints endpoints) => Examples.Settings(endpoints, graph: false);
}

sealed class DatabaseFixture : CassieXunitFixture
{
    protected override void ConfigureServices(IServiceCollection services, string connectionString) =>
        services.AddPortia().AddCassie(connectionString).AddCassieSchema("example", ExampleSchema.InitializeAsync);
}
