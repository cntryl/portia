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
            .AddCassieSchema("example", 1, ExampleSchema.InitializeAsync)
            .RequireCassieSchema("example")
            .AddFitz(new ClientConfig(fitz), options =>
                options.DisableRequestWorkers().UseFleet(new FleetRunOptions { MembershipSelector = "lease://example/members/*" }));

        if (graph)
        {
            builder.Services.AddScoped<IGraphRepository, GraphRepository>();
            portia.AddEventStreamSource<ExampleEvent>(GraphProjector.Source)
                .AddProjector<GraphProjector, IGraphRepository>(new ProjectorIdentity("graph", GraphProjector.Source));
        }
        else
        {
            builder.Services.AddScoped<IGlobalRepository, GlobalRepository>();
            builder.Services.AddScoped<ITenantRepository, TenantRepository>();
            portia.AddEventStreamSource<ExampleEvent>(GlobalProjector.Source)
                .AddProjector<GlobalProjector, IGlobalRepository>(new ProjectorIdentity("global", GlobalProjector.Source));
            portia.AddEventStreamSource<ExampleEvent>(TenantProjector.Source)
                .AddProjector<TenantProjector, ITenantRepository>(new ProjectorIdentity("tenant", TenantProjector.Source));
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
[Discriminator("example-event", 1)]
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
    /// <param name="schema">The native schema transaction.</param>
    /// <param name="ct">Cancels initialization.</param>
    /// <returns>A task that completes when the schema exists.</returns>
    public static async ValueTask InitializeAsync(CassieProjectionSchema schema, CancellationToken ct)
    {
        string[] definitions =
        [
            "CREATE TABLE example_rows (id TEXT PRIMARY KEY, value TEXT NOT NULL)",
            "CREATE TABLE example_people (id BIGINT PRIMARY KEY, name TEXT NOT NULL)",
            "CREATE TABLE example_links (id BIGINT PRIMARY KEY, source_id BIGINT NOT NULL, target_id BIGINT NOT NULL)",
            "CREATE PROPERTY GRAPH example_graph VERTEX TABLES (example_people AS person KEY (id) LABEL person PROPERTIES (id, name)) EDGE TABLES (example_links AS link KEY (id) SOURCE KEY (source_id) REFERENCES person (id) DESTINATION KEY (target_id) REFERENCES person (id) LABEL knows PROPERTIES (id))"
        ];

        foreach (var definition in definitions)
        {
            await using var command = schema.CreateCommand(definition);
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
abstract class ExampleRepository(CassieProjectionDatabase database, string name) : CassieProjectionStore(database, name)
{
    public async ValueTask AddRowAsync(ProjectionWriteBatch batch, string value, CancellationToken ct)
    {
        await using var command = CreateCommand(batch, "INSERT INTO example_rows (id, value) VALUES (@id, @value)");
        command.Parameters.Add(new CassieParameter { ParameterName = "id", Value = GetBatchProjectionKey(batch) + value });
        command.Parameters.Add(new CassieParameter { ParameterName = "value", Value = value });
        await command.ExecuteNonQueryAsync(ct);
    }
}
interface IGlobalRepository
{
    ValueTask AddRowAsync(ProjectionWriteBatch batch, string value, CancellationToken ct);
}
interface ITenantRepository
{
    ValueTask AddRowAsync(ProjectionWriteBatch batch, string value, CancellationToken ct);
}
interface IGraphRepository
{
    ValueTask AddGraphAsync(ProjectionWriteBatch batch, CancellationToken ct);
}
sealed class GlobalRepository(CassieProjectionDatabase db) : ExampleRepository(db, "global"), IGlobalRepository;
sealed class TenantRepository(CassieProjectionDatabase db) : ExampleRepository(db, "tenant"), ITenantRepository;
sealed class GraphRepository(CassieProjectionDatabase db) : ExampleRepository(db, "graph"), IGraphRepository
{
    public async ValueTask AddGraphAsync(ProjectionWriteBatch batch, CancellationToken ct)
    {
        await using var command = CreateCommand(batch, "INSERT INTO example_people (id, name) VALUES (1, 'a'), (2, 'b')");
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "INSERT INTO example_links (id, source_id, target_id) VALUES (1, 1, 2)";
        await command.ExecuteNonQueryAsync(ct);
    }
}

sealed class GraphProjector(IGraphRepository repository) : IBatchProjectorHandler<ExampleEvent>
{
    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("example", "directory");

    public async ValueTask<Result> HandleAsync(System.Collections.Generic.IReadOnlyList<IProjectorContext<ExampleEvent>> contexts, CancellationToken ct)
    {
        if (contexts.Count > 0)
            await repository.AddGraphAsync(contexts[0].Batch, ct);

        return Result.Success;
    }
}
sealed class GlobalProjector(IGlobalRepository repository) : IBatchProjectorHandler<ExampleEvent>
{
    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("global", "rules");

    public async ValueTask<Result> HandleAsync(System.Collections.Generic.IReadOnlyList<IProjectorContext<ExampleEvent>> contexts, CancellationToken ct)
    {
        foreach (var context in contexts)
            await repository.AddRowAsync(context.Batch, context.Trigger.Value, ct);

        return Result.Success;
    }
}
sealed class TenantProjector(ITenantRepository repository) : IBatchProjectorHandler<ExampleEvent>
{
    public static EventStreamPattern Source { get; } = EventStreamPattern.ForTenant("cases");

    public async ValueTask<Result> HandleAsync(System.Collections.Generic.IReadOnlyList<IProjectorContext<ExampleEvent>> contexts, CancellationToken ct)
    {
        foreach (var context in contexts)
            await repository.AddRowAsync(context.Batch, context.Trigger.Value, ct);

        return Result.Success;
    }
}
