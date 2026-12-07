using System;
using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Fitz;
using Cntryl.Portia;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Example.App;

/// <summary>An example Portia application: Fitz event streams, Cassie projections, and two HTTP routes.</summary>
public sealed class Program
{
    /// <summary>Runs the application.</summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns>A task that completes when the application stops.</returns>
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var cassie = builder.Configuration.GetConnectionString("Cassie") ?? throw new InvalidOperationException("Configure ConnectionStrings:Cassie.");
        var fitz = new Uri(builder.Configuration["Fitz:Endpoint"] ?? throw new InvalidOperationException("Configure Fitz:Endpoint."));
        var graph = builder.Configuration.GetValue<bool>("Example:Graph");
        var catalog = new DomainEventTypeCatalog().Register<ExampleEvent>(1, "example.event");
        var options = new JsonSerializerOptions { TypeInfoResolver = ExampleJsonContext.Default };
        builder.Services.AddSingleton<IDomainEventSerializer>(new JsonDomainEventSerializer(catalog, null, options));
        builder.Services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(new TenantId("tenant-a"), new TenantId("tenant-b")));
        var portia = builder.Services.AddPortia().AddCassie(cassie)
            .AddCassieSchema("example", ExampleSchema.InitializeAsync)
            .AddFitz(new ClientConfig(fitz), options =>
                options.DisableRequestWorkers().UseFleet(new FleetRunOptions { MembershipSelector = "lease://example/members/*" }));

        if (graph)
        {
            builder.Services.AddScoped<GraphRepository>();
            portia.AddProjector<GraphProjector>("graph", WorkloadScope.Global);
        }
        else
        {
            builder.Services.AddScoped<GlobalRepository>();
            builder.Services.AddScoped<TenantRepository>();
            portia.AddProjector<GlobalProjector>("global", WorkloadScope.Global);
            portia.AddProjector<TenantProjector>("tenant", WorkloadScope.PerTenant);
        }

        portia.AddWorkers();
        builder.Services.AddAuthentication("Example")
            .AddScheme<AuthenticationSchemeOptions, ExampleAuthenticationHandler>("Example", null);
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.MapPost("/tenants/{tenant}/cases", async (string tenant, ClaimsPrincipal user, IEventStore events, CancellationToken ct) =>
        {
            await ExampleEvents.AppendAsync(events, tenant, "cases", new ExampleEvent(user.Identity?.Name ?? "anonymous"), ct);
            return Results.Accepted();
        }).RequireAuthorization();
        app.MapGet("/cases/count", async (CassieDataSource source, CancellationToken ct) =>
        {
            await using var connection = await source.OpenConnectionAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM example_rows";
            var count = Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            return Results.Text(count.ToString(CultureInfo.InvariantCulture));
        }).RequireAuthorization();
        await app.RunAsync();
    }
}

sealed class ExampleAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder
) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
}

/// <summary>An example domain event.</summary>
/// <param name="Value">The projected value.</param>
public sealed record ExampleEvent(string Value) : DomainEvent;

[JsonSerializable(typeof(ExampleEvent))]
sealed partial class ExampleJsonContext : JsonSerializerContext;

/// <summary>Appends example events.</summary>
public static class ExampleEvents
{
    /// <summary>Appends one event to a new stream.</summary>
    /// <param name="store">The event store.</param>
    /// <param name="realm">The stream realm, such as a tenant.</param>
    /// <param name="area">The stream area.</param>
    /// <param name="ev">The event.</param>
    /// <param name="ct">Cancels the append.</param>
    /// <returns>A task that completes when the event is committed.</returns>
    public static async ValueTask AppendAsync(IEventStore store, string realm, string area, ExampleEvent ev, CancellationToken ct = default)
    {
        var id = Uuid.CreateVersion4();
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, 1, DateTimeOffset.UtcNow));
        await store.AppendAsync(new EventStreamAddress(realm, area, id.ToString()), 0, [ev], ct);
    }
}

/// <summary>Creates the example Cassie schema.</summary>
public static class ExampleSchema
{
    /// <summary>Creates the example tables and graph.</summary>
    /// <param name="services">A scoped service provider.</param>
    /// <param name="ct">Cancels initialization.</param>
    /// <returns>A task that completes when the schema exists.</returns>
    public static async ValueTask InitializeAsync(IServiceProvider services, CancellationToken ct)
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

