using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Acme.Accounts.Common.Features.Accounts.Commands;
using Acme.Accounts.Common.Features.Accounts.Models;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Core.Features.Accounts;
using Acme.Accounts.Core.Features.Accounts.Repositories;
using Acme.Accounts.Core.Features.Transactions;
using Cntryl.Portia;
using Cntryl.Portia.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi;
using PortiaSmoke.Contracts;
using PortiaSmoke.ExternalContracts;

var accountsTenant = new TenantId("native-accounts");
var accountId = Uuid.CreateVersion4();
await using (var accounts = new ApplicationFixture(portia =>
             {
                 _ = portia.Services.AddScoped<IAccountReadRepository, SmokeAccountReads>();
                 _ = portia.AddAccountsFeature(accountsTenant, new ConfigurationBuilder().Build()).AddTransactionsFeature();
             }))
{
    var opened = await accounts.SendAsync(new OpenAccount(accountsTenant, accountId), RequestActor.System);
    var posted = await accounts.SendAsync(new DepositFunds(accountsTenant, accountId, 125, Uuid.CreateVersion4()), RequestActor.System);

    if (!opened.IsSuccess || !posted.IsSuccess)
        throw new InvalidOperationException("The packed native consumer could not dispatch the grouped Accounts commands.");
}

var generatedCatalog = new DomainEventTypeCatalog().AddPortiaGeneratedDomainEvents();
if (!generatedCatalog.TryResolve("smoke.catalog.changed", 1, out var catalogEvent)
    || catalogEvent != typeof(SmokeCatalogChanged))
{
    throw new InvalidOperationException("The packed generated event catalog did not resolve its declared event.");
}

var scenario = new ProjectorScenario().Given(new SmokeCatalogChanged(), new SmokeCatalogConfirmed());
var source = EventStreamPattern.ForPattern("smoke", "catalog");
var smokeStore = new SmokeProjectionStore();
void AddSmokeProjection(PortiaBuilder portia)
{
    _ = portia.Services.AddScoped<ISmokeProjection>(_ => smokeStore);
    _ = portia.AddEventStreamSource<SmokeCatalogChanged>(source)
        .AddEventStreamSource<SmokeCatalogConfirmed>(source)
        .AddProjector<SmokeProjector, ISmokeProjection>(new ProjectorIdentity("SmokeProjector", source));
}

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
_ = builder.Services.AddPortiaProbes().AddReadinessCheck<SmokeReadiness>("native-consumer");
var startupGate = new SmokeStartupGate();
_ = builder.Services.AddSingleton(startupGate);
_ = builder.Services.AddSingleton<SmokeGuardProbe>();
_ = builder.Services.AddSingleton<SmokeContinuationProbe>();
_ = builder.Services.AddScoped<SmokeReferenceData>();
var portia = builder.Services.AddPortia().RequireDependency<SmokeDependency>("native-startup");
_ = portia.AddLocalReadCache<string, string>("native.reference-data",
    new LocalReadCacheOptions(sizeLimit: 2, pendingLimit: 1, maximumAge: TimeSpan.FromMinutes(1)),
    static (scope, key, _) => scope.GetRequiredService<SmokeReferenceData>().LoadAsync(key));
AddSmokeProjection(portia);
_ = portia.ConfigureJson(options =>
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        options.TypeInfoResolver = PortiaJsonMetadata.Resolver.WithAddedModifier(static info =>
        {
            if (info.Type == typeof(SmokeBinding))
            {
                foreach (var property in info.Properties)
                    property.Name = "wire_" + property.Name;
            }
        });
    })
    .AddExample("external", new App_A.FirstPayload("example"), use: PortiaContractUse.Output)
    .AddHttp(options =>
    {
        _ = options.OpenApi.AddDocument("partner");
        options.OpenApi.ConfigureDocument = SmokeScheduleGuard.Describe;
        options.OpenApiSchemaType = type => type == typeof(SmokeNames)
            ? typeof(string[])
            : type == typeof(SmokeCount) ? typeof(int) : null;
    })
    .AddRequestFeature(static feature => feature
        .AddRequestHandler<SmokeUnmappedHandler>()
        .AddRequestHandler<SmokeRequestHandler>())
    .AddRequestHandler<SmokeUploadHandler>()
    .AddRequestHandler<SmokeBindingHandler>()
    .AddRequestHandler<SmokeQuoteHandler>()
    .AddRequestGuard<SmokeQuoteGuard>()
    .AddRequestHandler<SmokePageHandler>()
    .AddRequestHandler<SmokeScheduleHandler>()
    .AddRequestGuard<SmokeScheduleGuard>()
    .AddRequestHandler<SmokeRenameHandler>()
    .AddRequestHandler<SmokeArchiveHandler>()
    .AddRequestHandler<SmokeCreateHandler>()
    .AddRequestHandler<SmokeReplaceHandler>()
    .AddRequestPipelineBehavior<SmokeRequestBehavior>();
AddHandler<SmokeExternalHandler>(portia);
Func<PortiaBuilder> addGuard = portia.AddRequestGuard<SmokeRequestGuard>;
_ = addGuard();

static void AddHandler<T>(PortiaBuilder portia) where T : class =>
    _ = portia.AddRequestHandler<T>();

_ = builder.Services.AddCors(options => options.AddPolicy("smoke", policy => policy.WithOrigins("https://trusted.example")));
var app = builder.Build();
var labels = app.Services.GetRequiredKeyedService<LocalReadCache<string, string>>("native.reference-data");
var cachedLabel = await labels.GetAsync("US");

if (cachedLabel != "label:US" || !ReferenceEquals(cachedLabel, await labels.GetAsync("US")))
    throw new InvalidOperationException("The packed local read cache did not retain its scoped result.");

if (await labels.GetAsync("CA") != "label:CA")
    throw new InvalidOperationException("The packed local read cache did not create a fresh load scope.");

using (var scope = app.Services.CreateScope())
{
    if (scope.ServiceProvider.GetService<SmokeProjector>() is null)
        throw new InvalidOperationException("Native projector registration lost its application type.");

    await scenario.RunAsync<SmokeProjector>(AddSmokeProjection);

    var checkpoint = await smokeStore.LoadCheckpointAsync(new CheckpointIdentity("SmokeProjector", source));

    if (smokeStore.Events != "OC" || checkpoint == ProjectionCheckpoint.Start)
        throw new InvalidOperationException("The native projector did not commit the ordered events and checkpoint.");
}

List<string> smokeEffects = [];
await new ReactorScenario().Given(new SmokeCatalogChanged(), new SmokeCatalogChanged(), new SmokeCatalogConfirmed())
    .RunAsync<SmokeReactor>(builder =>
    {
        _ = builder.Services.AddSingleton(smokeEffects);
        _ = builder.AddReactor<SmokeReactor>("SmokeReactor", source);
    });

if (!smokeEffects.SequenceEqual(["changed:2", "confirmed"]))
    throw new InvalidOperationException("The native reactor did not deliver batch and single handlers in source order.");

_ = app.UseCors("smoke");
_ = app.MapPortiaProbes();
_ = app.MapPortiaOpenApi();
_ = app.MapPortiaGet<SmokeExternalRequest, App_A.FirstPayload>("/external-contract");
_ = app.MapPortiaGet<SmokeRequest, SmokePayload>("/smoke", endpoint => endpoint
    .Describe(x => x.Name, "Requested name.").DescribeResponse("Native response."));
_ = app.MapPortiaPost<SmokeBinding, string>("/smoke-binding", endpoint => endpoint.Describe(x => x.A, "First value.")
    .RequestExample("binding", new SmokeBinding(11, 22)).ResponseExample(200, "binding", "11,22"));
_ = app.MapGroup("/native").MapPortiaPost<SmokeCreate, PortiaCreateOutcome<SmokeResource>>("/resources",
    endpoint => endpoint.Created("/native/resources/{id}", includePayload: false));
_ = app.MapPortiaPut<SmokeReplace, PortiaCreateOutcome<SmokeResource>>("/native/resources/{resource}",
    endpoint => endpoint.Created("/native/resources/{id}", includePayload: false));
_ = app.MapPortiaGet<SmokeQuote, DecimalString>("/smoke-quotes/{amount}");
_ = app.MapPortiaGet<SmokePage, Page<string>>("/smoke-page");
_ = app.MapPortiaPost<SmokeSchedule, string>("/smoke-schedule");
_ = app.MapPortiaPutByBody("/smoke-assets/{id}", "smokeAsset", "mode")
    .Case<SmokeRename>("rename").Case<SmokeArchive>("archive");
_ = app.MapPortiaPost<SmokeUpload, int>("/smoke-upload", endpoint => endpoint
    .Accepts<Stream>("application/octet-stream")
    .OnBind(async (http, ct) =>
    {
        await using var body = new MemoryStream();
        await http.Request.Body.CopyToAsync(body, ct);
        return new SmokeUpload(checked((int)body.Length));
    })
    .Produces<Stream>(StatusCodes.Status200OK, "application/octet-stream")
    .OnResult((_, result) => result.IsSuccess
        ? Results.Bytes(Encoding.UTF8.GetBytes(result.Value.ToString()), "application/octet-stream")
        : null));
// Referenced internal contexts are composed through public factory metadata, with reflection disabled.
if (JsonSerializer.IsReflectionEnabledByDefault)
    throw new InvalidOperationException("JSON reflection must be disabled in the NativeAOT consumer.");

var externalMetadata = PortiaJsonMetadata.For<ExternalValue>();
if (JsonSerializer.Deserialize("""{"DisplayName":"Acme"}""", externalMetadata) is not { DisplayName: "Acme" })
    throw new InvalidOperationException("Explicit metadata lookup did not describe the external DTO.");

var jsonOptions = app.Services.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);

var versioned = JsonSerializer.Deserialize<SmokeVersioned<string>>(
    """{"item":"quote","version":"v1"}""", jsonOptions);
if (versioned is not { Item: "quote", Version: "v1" })
    throw new InvalidOperationException("Native JSON metadata lost a required member on a generic record.");
var firstType = jsonOptions.GetTypeInfo<App_A.FirstPayload>();
var secondType = jsonOptions.GetTypeInfo<App.SecondPayload>();

if (JsonSerializer.Serialize(new App_A.FirstPayload("contracts"), firstType) != "{\"value\":\"contracts\"}"
    || JsonSerializer.Deserialize("{\"value\":42}", secondType)?.Value != 42)
{
    throw new InvalidOperationException("Referenced JSON context composition failed.");
}

var yamlPath = Path.Combine(Path.GetTempPath(), $"portia-native-openapi-{Guid.NewGuid():N}.yml");
string exportedYaml;
try
{
    await app.WritePortiaOpenApiYamlAsync(yamlPath);
    exportedYaml = await File.ReadAllTextAsync(yamlPath);
}
finally
{
    File.Delete(yamlPath);
}

var starting = app.StartAsync();
await startupGate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
using (var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) })
{
    using var pending = await client.GetAsync("/readyz");
    using var blocked = await client.GetAsync("/external-contract");

    if (pending.StatusCode != HttpStatusCode.ServiceUnavailable || blocked.StatusCode != HttpStatusCode.ServiceUnavailable)
        throw new InvalidOperationException("The packed native API admitted work before its dependency was ready.");

    startupGate.Release.SetResult();
    await starting;
    using var readiness = await client.GetAsync("/readyz");
    _ = readiness.EnsureSuccessStatusCode();
    await using var scope = app.Services.CreateAsyncScope();
    var local = await scope.ServiceProvider.GetRequiredService<IRequestBus>().SendAsync(new SmokeUnmapped(), RequestActor.System);
    using var unmapped = await client.GetAsync("/smoke-unmapped");

    if (!local.IsSuccess || unmapped.StatusCode != HttpStatusCode.NotFound)
        throw new InvalidOperationException("Selecting a request feature exposed a request without an HTTP mapping.");

    if (!string.Equals(exportedYaml, await client.GetStringAsync("/openapi/v1.yml"), StringComparison.Ordinal))
        throw new InvalidOperationException("Exported native OpenAPI YAML differs from the served document.");

    foreach (var (repeated, expected) in new[] { (false, HttpStatusCode.Created), (true, HttpStatusCode.OK) })
    {
        using var createBody = new StringContent(repeated ? """{"repeated":true}""" : """{"repeated":false}""",
            Encoding.UTF8, "application/json");
        using var create = await client.PostAsync("/native/resources", createBody);

        if (create.StatusCode != expected || create.Headers.Location?.OriginalString != "/native/resources/1" ||
            (await create.Content.ReadAsStringAsync()).Length != 0)
        {
            throw new InvalidOperationException($"Unexpected bodyless create response: {(int)create.StatusCode}.");
        }
    }

    using var replaceBody = new StringContent("{}", Encoding.UTF8, "application/json");
    using var replace = await client.PutAsync("/native/resources/1", replaceBody);

    if (replace.StatusCode != HttpStatusCode.NoContent || replace.Headers.Location?.OriginalString != "/native/resources/1" ||
        (await replace.Content.ReadAsStringAsync()).Length != 0)
    {
        throw new InvalidOperationException($"Unexpected bodyless replace response: {(int)replace.StatusCode}.");
    }

    using var quote = await client.GetAsync("/smoke-quotes/1.0000000000000000000000000001");

    if (quote.StatusCode != HttpStatusCode.OK ||
        await quote.Content.ReadAsStringAsync() != "\"1.0000000000000000000000000001\"")
    {
        throw new InvalidOperationException("Native decimal string lost precision.");
    }

    using var exclusive = await client.GetAsync("/smoke-quotes/1");

    if (exclusive.StatusCode != HttpStatusCode.BadRequest)
        throw new InvalidOperationException("Native quote policy accepted its exclusive lower bound.");

    using var rounded = await client.GetAsync("/smoke-quotes/1.00000000000000000000000000001");

    if (rounded.StatusCode != HttpStatusCode.BadRequest)
        throw new InvalidOperationException("Native decimal string accepted a rounded value.");

    using var cap = await client.GetAsync("/smoke-quotes/1.5?limit=10");
    using var aboveCap = await client.GetAsync("/smoke-quotes/1.5?limit=10.000000000000000000000000001");

    if (cap.StatusCode != HttpStatusCode.OK || aboveCap.StatusCode != HttpStatusCode.BadRequest)
        throw new InvalidOperationException("Native one-sided decimal range did not enforce its exact limit.");

    using var firstPage = await client.GetAsync("/smoke-page?limit=1&includeTotal=true");
    using var pageJson = JsonDocument.Parse(await firstPage.Content.ReadAsStringAsync());
    var next = pageJson.RootElement.GetProperty("nextCursor").GetString();
    using var secondPage = await client.GetAsync("/smoke-page?cursor=" + next);
    using var invalidPage = await client.GetAsync("/smoke-page?limit=201");

    if (firstPage.StatusCode != HttpStatusCode.OK || pageJson.RootElement.GetProperty("total").GetInt32() != 2 ||
        next is null || secondPage.StatusCode != HttpStatusCode.OK ||
        await secondPage.Content.ReadAsStringAsync() != """{"items":["second"]}""" ||
        invalidPage.StatusCode != HttpStatusCode.BadRequest)
    {
        throw new InvalidOperationException("Generated page binding or continuation failed in NativeAOT.");
    }

    using var missingSchedule = new StringContent("""{"plan":"scheduled"}""", Encoding.UTF8, "application/json");
    using var scheduleFailure = await client.PostAsync("/smoke-schedule", missingSchedule);

    if (scheduleFailure.StatusCode != HttpStatusCode.BadRequest)
        throw new InvalidOperationException("Native conditional validation accepted a missing value.");

    if (!(await scheduleFailure.Content.ReadAsStringAsync()).Contains("Scheduled jobs require a nonblank schedule.", StringComparison.Ordinal))
        throw new InvalidOperationException("Native conditional validation did not apply the application's schedule policy.");

    using var manual = new StringContent("""{"plan":"manual"}""", Encoding.UTF8, "application/json");
    using var scheduleSuccess = await client.PostAsync("/smoke-schedule", manual);

    if (scheduleSuccess.StatusCode != HttpStatusCode.OK)
        throw new InvalidOperationException("Native conditional validation rejected an inactive condition.");

    using var renameBody = new StringContent("""{"mode":"rename","name":"Native"}""", Encoding.UTF8, "application/json");
    using var rename = await client.PutAsync("/smoke-assets/1", renameBody);

    if (rename.StatusCode != HttpStatusCode.NoContent)
        throw new InvalidOperationException("Native typed PUT case did not bind and dispatch.");

    using var unknownBody = new StringContent("""{"mode":"unknown"}""", Encoding.UTF8, "application/json");
    using var unknown = await client.PutAsync("/smoke-assets/1", unknownBody);

    if (unknown.StatusCode != HttpStatusCode.BadRequest)
        throw new InvalidOperationException("Native typed PUT accepted an unknown selector.");

    using var bindingBody = new StringContent("{\"wire_a\":11,\"wire_b\":22}", Encoding.UTF8, "application/json");
    using var bindingResponse = await client.PostAsync("/smoke-binding", bindingBody);
    var bindingResult = await bindingResponse.Content.ReadAsStringAsync();

    if (bindingResponse.StatusCode != HttpStatusCode.OK || bindingResult != "\"11,22\"")
        throw new InvalidOperationException($"Renamed native JSON members lost constructor identity: {bindingResult}");

    using var invalid = await client.GetAsync("/smoke?name=%20%20");

    if (invalid.StatusCode != HttpStatusCode.BadRequest)
        throw new InvalidOperationException("Native compiled Required validation accepted whitespace.");

    var response = await client.GetStringAsync("/smoke?name=native-aot");
    using var payload = JsonDocument.Parse(response);

    if (payload.RootElement.GetProperty("display_name").GetString() != "native-aot" ||
        payload.RootElement.GetProperty("aliases")[0].GetString() != "native-aot" ||
        payload.RootElement.GetProperty("groups").GetProperty("primary")[0].GetString() != "native-aot" ||
        payload.RootElement.GetProperty("count").GetInt32() != 42 ||
        payload.RootElement.GetProperty("empty_count").ValueKind != JsonValueKind.Null ||
        payload.RootElement.GetProperty("variant").GetProperty("kind").GetString() != "names" ||
        payload.RootElement.GetProperty("variant").GetProperty("names")[0].GetString() != "native-aot")
    {
        throw new InvalidOperationException($"Unexpected response: {response}");
    }

    // Describing an endpoint is the part of the OpenAPI path most easily lost to an AOT-motivated
    // change, so the native run proves the document still names the mapping, not just that the
    // document is served.
    var document = await client.GetStringAsync("/openapi/v1.json");

    if (!document.Contains("\"operationId\": \"smokeRequest\"", StringComparison.Ordinal))
        throw new InvalidOperationException($"Portia endpoint missing from OpenAPI document: {document}");

    using var openApi = JsonDocument.Parse(document);
    using var partnerOpenApi = JsonDocument.Parse(await client.GetStringAsync("/openapi/partner.json"));

    if (partnerOpenApi.RootElement.GetProperty("info").GetProperty("version").GetString() != "partner" ||
        partnerOpenApi.RootElement.GetProperty("paths").GetProperty("/smoke").GetProperty("get")
            .GetProperty("operationId").GetString() != "smokeRequest")
    {
        throw new InvalidOperationException("The named NativeAOT document did not include the shared operation.");
    }

    var bindingProperties = openApi.RootElement.GetProperty("paths").GetProperty("/smoke-binding").GetProperty("post")
        .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema")
        .GetProperty("properties");

    if (!bindingProperties.TryGetProperty("wire_a", out _) || !bindingProperties.TryGetProperty("wire_b", out _))
        throw new InvalidOperationException($"Native OpenAPI lost the resolved JSON member names: {document}");

    var inputExample = openApi.RootElement.GetProperty("paths").GetProperty("/smoke-binding").GetProperty("post")
        .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("examples")
        .GetProperty("binding").GetProperty("value");

    if (inputExample.GetProperty("wire_a").GetInt32() != 11 || inputExample.GetProperty("wire_b").GetInt32() != 22)
        throw new InvalidOperationException("Native typed input examples lost resolver-renamed members.");

    var components = openApi.RootElement.GetProperty("components").GetProperty("schemas");
    var externalSchema = ResolveSchema(openApi.RootElement.GetProperty("paths").GetProperty("/external-contract").GetProperty("get")
        .GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema"), components);

    if (externalSchema.GetProperty("description").GetString() != "Referenced payload." ||
        externalSchema.GetProperty("title").GetString() != "Referenced payload title" ||
        externalSchema.GetProperty("examples")[0].GetProperty("value").GetString() != "example" ||
        externalSchema.GetProperty("properties").GetProperty("value").GetProperty("description").GetString() != "Referenced value.")
    {
        throw new InvalidOperationException("Native OpenAPI lost descriptions exported by a referenced context factory.");
    }

    var schema = openApi.RootElement.GetProperty("paths").GetProperty("/smoke").GetProperty("get")
        .GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json")
        .GetProperty("schema");
    var schemaId = schema.GetProperty("$ref").GetString()!.Split('/')[^1];
    var properties = components.GetProperty(schemaId).GetProperty("properties");
    var scheduleSchema = openApi.RootElement.GetProperty("paths").GetProperty("/smoke-schedule").GetProperty("post")
        .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");

    if (scheduleSchema.GetProperty("if").GetProperty("properties").GetProperty("plan").GetProperty("const").GetString() != "scheduled" ||
        scheduleSchema.GetProperty("then").GetProperty("required")[0].GetString() != "schedule")
    {
        throw new InvalidOperationException("Native schedule schema lost the application's conditional input rule.");
    }

    if (components.GetProperty(schemaId).GetProperty("description").GetString() != "Native payload." ||
        properties.GetProperty("display_name").GetProperty("description").GetString() != "Display name." ||
        bindingProperties.GetProperty("wire_a").GetProperty("description").GetString() != "First value.")
    {
        throw new InvalidOperationException("Native descriptions lost CLR member identity.");
    }

    if (!properties.TryGetProperty("display_name", out _) || properties.TryGetProperty("displayName", out _))
        throw new InvalidOperationException($"Portia schema does not match its JSON contract: {document}");

    var aliases = properties.GetProperty("aliases");
    var aliasItemType = aliases.GetProperty("items").GetProperty("type");
    var stringItems = aliasItemType.ValueKind == JsonValueKind.Array
        ? aliasItemType.EnumerateArray().Any(type => type.GetString() == "string")
        : aliasItemType.GetString() == "string";

    if (!aliases.GetProperty("type").EnumerateArray().Any(type => type.GetString() == "array") || !stringItems)
        throw new InvalidOperationException($"Converted collection schema is not a typed array: {document}");

    var groups = ResolveSchema(properties.GetProperty("groups"), components);
    var groupValues = ResolveSchema(groups.GetProperty("additionalProperties"), components);

    if (!HasSchemaType(groups, "object") || groups.TryGetProperty("items", out _) ||
        !HasSchemaType(groupValues, "array") || !HasSchemaType(ResolveSchema(groupValues.GetProperty("items"), components), "string"))
    {
        throw new InvalidOperationException($"Converted dictionary values are not typed arrays: {document}");
    }

    foreach (var name in new[] { "count", "empty_count" })
    {
        var count = ResolveSchema(properties.GetProperty(name), components);

        if (!HasSchemaType(count, "integer") || !HasSchemaType(count, "null") || count.TryGetProperty("items", out _))
            throw new InvalidOperationException($"Nullable converted value schema does not reuse its underlying type mapping: {document}");
    }

    var variants = ResolveSchema(properties.GetProperty("variant"), components).GetProperty("anyOf");
    var namesVariant = variants.EnumerateArray().Select(variant => ResolveSchema(variant, components)).Single(variant =>
        variant.TryGetProperty("properties", out var members) && members.TryGetProperty("names", out _));
    var variantNames = ResolveSchema(namesVariant.GetProperty("properties").GetProperty("names"), components);

    if (!HasSchemaType(variantNames, "array") || HasSchemaType(variantNames, "null") ||
        !HasSchemaType(ResolveSchema(variantNames.GetProperty("items"), components), "string"))
    {
        throw new InvalidOperationException($"Polymorphic converted property is not a typed array: {document}");
    }

    var recursiveId = properties.GetProperty("next_node").GetProperty("properties").GetProperty("next_node").GetProperty("$ref").GetString()!.Split('/')[^1];

    if (!components.GetProperty(recursiveId).GetProperty("properties").TryGetProperty("display_name", out _))
        throw new InvalidOperationException($"Recursive Portia schema does not resolve: {document}");

    var createResponses = openApi.RootElement.GetProperty("paths").GetProperty("/native/resources")
        .GetProperty("post").GetProperty("responses");

    if (createResponses.EnumerateObject().Count(response => response.Name.StartsWith('2')) != 2)
        throw new InvalidOperationException("Bodyless create must document exactly two success responses.");

    foreach (var status in new[] { "200", "201" })
    {
        var createResponse = createResponses.GetProperty(status);

        if (createResponse.TryGetProperty("content", out _) ||
            !createResponse.GetProperty("headers").TryGetProperty("Location", out _))
        {
            throw new InvalidOperationException($"Unexpected bodyless create OpenAPI response: {createResponse}.");
        }
    }

    var uploadOperation = openApi.RootElement.GetProperty("paths").GetProperty("/smoke-upload").GetProperty("post");
    var uploadRequestSchema = uploadOperation.GetProperty("requestBody").GetProperty("content")
        .GetProperty("application/octet-stream").GetProperty("schema");
    var uploadResponseSchema = uploadOperation.GetProperty("responses").GetProperty("200").GetProperty("content")
        .GetProperty("application/octet-stream").GetProperty("schema");

    if (uploadRequestSchema.GetProperty("type").GetString() != "string" ||
        uploadRequestSchema.GetProperty("format").GetString() != "binary" ||
        uploadResponseSchema.GetProperty("type").GetString() != "string" ||
        uploadResponseSchema.GetProperty("format").GetString() != "binary")
    {
        throw new InvalidOperationException($"Custom stream schemas are not binary: {document}");
    }

    using var content = new StreamContent(new MemoryStream([1, 2, 3, 4], writable: false));
    content.Headers.ContentType = new("application/octet-stream");
    using var upload = await client.PostAsync("/smoke-upload", content);
    var uploadResponse = await upload.Content.ReadAsStringAsync();

    if (!upload.IsSuccessStatusCode || uploadResponse != "4")
        throw new InvalidOperationException($"Unexpected custom-body response: {(int)upload.StatusCode} {uploadResponse}");

    var guardProbe = app.Services.GetRequiredService<SmokeGuardProbe>();

    if (guardProbe.Calls != 2)
        throw new InvalidOperationException($"Expected the family-scoped request guard twice, but saw {guardProbe.Calls} calls.");

    // Cross-origin protection trusts exactly the origins the CORS pipeline allows, which the native
    // build decides through the CORS service Portia wraps at startup.
    foreach (var (origin, expected) in new[]
             {
                 ("https://trusted.example", HttpStatusCode.OK),
                 ("https://attacker.example", HttpStatusCode.Forbidden)
             })
    {
        using var crossOrigin = new HttpRequestMessage(HttpMethod.Post, "/smoke-upload")
        {
            Content = new ByteArrayContent([1])
        };

        crossOrigin.Content.Headers.ContentType = new("application/octet-stream");
        crossOrigin.Headers.Add("Sec-Fetch-Site", "cross-site");
        crossOrigin.Headers.Add("Origin", origin);
        using var rejection = await client.SendAsync(crossOrigin);

        if (rejection.StatusCode != expected)
        {
            throw new InvalidOperationException(
                $"Cross-origin upload from {origin} returned {(int)rejection.StatusCode}, expected {(int)expected}.");
        }
    }
}

// This path also runs from freshly packed packages on Linux NativeAOT in CI.
await using (var scope = app.Services.CreateAsyncScope())
{
    var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
    var unaryOutcome = (await bus.SendAsync(new SmokeRequest("unary"), RequestActor.System)).WithoutValue();

    if (!unaryOutcome.IsSuccess)
        throw new InvalidOperationException("Native unary dispatch failed.");

    var retained = await bus.SendAsync(new SmokeRequest("retain-continuation"), RequestActor.System);

    if (!retained.IsSuccess)
        throw new InvalidOperationException("Retaining smoke behavior failed.");

    var rejected = false;

    try
    {
        _ = await bus.SendAsync(new SmokeRequest("invoke-retained-continuation"), RequestActor.System);
    }
    catch (InvalidOperationException failure) when (failure.Message ==
        "A request pipeline continuation may be invoked at most once and only during its behavior invocation.")
    {
        rejected = true;
    }

    if (!rejected)
        throw new InvalidOperationException("An expired pipeline continuation adopted a later invocation.");
}

await app.StopAsync();

static JsonElement ResolveSchema(JsonElement schema, JsonElement components)
{
    var visited = new HashSet<string>(StringComparer.Ordinal);

    while (schema.TryGetProperty("$ref", out var reference))
    {
        var target = reference.GetString()!;

        if (!target.StartsWith("#/components/schemas/", StringComparison.Ordinal) || !visited.Add(target))
            throw new InvalidOperationException($"Unexpected schema reference: {target}");

        schema = components.GetProperty(target.Split('/')[^1]);
    }

    return schema;
}

static bool HasSchemaType(JsonElement schema, string expected)
{
    if (!schema.TryGetProperty("type", out var type))
        return false;

    return type.ValueKind == JsonValueKind.Array
        ? type.EnumerateArray().Any(value => value.GetString() == expected)
        : type.GetString() == expected;
}

sealed class SmokeReferenceData
{
    bool _loaded;

    internal ValueTask<string?> LoadAsync(string key)
    {
        if (_loaded)
            throw new InvalidOperationException("The scoped source was reused for another fill.");

        _loaded = true;
        return ValueTask.FromResult<string?>($"label:{key}");
    }
}

sealed class SmokeStartupGate
{
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

sealed class SmokeDependency(SmokeStartupGate gate) : IStartupDependency
{
    public async ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct)
    {
        gate.Entered.TrySetResult();
        await gate.Release.Task.WaitAsync(ct).ConfigureAwait(false);
        return StartupDependencyStatus.Ready;
    }
}

sealed class SmokeReadiness : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(HealthCheckResult.Healthy());
}

[Discriminator("portia.smoke.native-aot.request")]
[RequestRoute("portia-smoke", "requests", "native-aot", "get")]
[RequestTransport("callable")]
sealed record SmokeRequest([System.ComponentModel.DataAnnotations.Required, System.ComponentModel.DataAnnotations.StringLength(64, MinimumLength = 1)] string Name) : IRequest<SmokePayload>, IReadOnlyRequest, ISmokeRequest;

sealed class SmokeAccountReads : IAccountReadRepository
{
    public ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ReadWithFreshnessAsync(
        TenantId tenant,
        Uuid accountId,
        CancellationToken ct
    ) => RequestError.Unavailable("No projection configured.").ToValueTask<ProjectionObservation<AccountReadModel?>>();

    public ValueTask<Result<AccountReadModel>> ReadCaughtUpAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
        GetAsync(tenant, accountId, ct);

    public ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct) =>
        RequestError.Unavailable("No projection configured.").ToValueTask<AccountReadModel>();
}

sealed record SmokeUnmapped : IRequest;

sealed class SmokeUnmappedHandler : IRequestHandler<SmokeUnmapped>
{
    public ValueTask<Result> HandleAsync(IRequestContext<SmokeUnmapped> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

sealed class SmokeRequestHandler : IRequestHandler<SmokeRequest, SmokePayload>
{
    public ValueTask<Result<SmokePayload>> HandleAsync(IRequestContext<SmokeRequest> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<SmokePayload>.Success(new SmokePayload(context.Request.Name,
            Aliases: new SmokeNames([context.Request.Name]),
            Groups: new Dictionary<string, SmokeNames> { ["primary"] = new([context.Request.Name]) },
            Count: new SmokeCount(42), Variant: new SmokeNamesVariant(new SmokeNames([context.Request.Name])))));
}

sealed class SmokeContinuationProbe
{
    public RequestPipelineNext<SmokePayload>? Retained { get; set; }
}

sealed class SmokeRequestBehavior(SmokeContinuationProbe probe) : IRequestPipelineBehavior<SmokeRequest, SmokePayload>
{
    public ValueTask<Result<SmokePayload>> HandleAsync(
        IRequestContext<SmokeRequest> context,
        RequestPipelineNext<SmokePayload> continuation,
        CancellationToken ct
    )
    {
        if (context.Request.Name == "retain-continuation")
        {
            probe.Retained = continuation;
            return ValueTask.FromResult(Result<SmokePayload>.Success(new SmokePayload(context.Request.Name)));
        }

        return context.Request.Name == "invoke-retained-continuation"
            ? probe.Retained!(ct)
            : continuation(ct);
    }
}

[System.ComponentModel.Description("Native payload.")]
sealed record SmokePayload([property: System.ComponentModel.Description("Display name.")] string DisplayName, SmokePayload? NextNode = null, SmokeNames? Aliases = null,
    Dictionary<string, SmokeNames>? Groups = null, SmokeCount? Count = null, SmokeCount? EmptyCount = null,
    SmokeVariant? Variant = null);

[JsonConverter(typeof(SmokeNamesConverter))]
sealed record SmokeNames(string[] Values);

sealed class SmokeNamesConverter : JsonConverter<SmokeNames>
{
    public override SmokeNames Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(JsonSerializer.Deserialize(ref reader,
            options.GetTypeInfo<string[]>())!);

    public override void Write(Utf8JsonWriter writer, SmokeNames value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.Values,
            options.GetTypeInfo<string[]>());
}

[JsonConverter(typeof(SmokeCountConverter))]
[System.ComponentModel.Description("Converted count.")]
readonly record struct SmokeCount(int Value);

sealed class SmokeCountConverter : JsonConverter<SmokeCount>
{
    public override SmokeCount Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(reader.GetInt32());

    public override void Write(Utf8JsonWriter writer, SmokeCount value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value.Value);
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SmokeNamesVariant), "names")]
[JsonDerivedType(typeof(SmokeTextVariant), "text")]
abstract record SmokeVariant;

sealed record SmokeNamesVariant(SmokeNames Names) : SmokeVariant;

sealed record SmokeTextVariant(string Description) : SmokeVariant;

[Discriminator("portia.smoke.native-aot.upload")]
[RequestRoute("portia-smoke", "requests", "native-aot", "upload")]
[RequestTransport("callable")]
sealed record SmokeUpload(int Length) : IRequest<int>, ISmokeRequest;

sealed class SmokeUploadHandler : IRequestHandler<SmokeUpload, int>
{
    public ValueTask<Result<int>> HandleAsync(IRequestContext<SmokeUpload> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<int>.Success(context.Request.Length));
}

[Discriminator("portia.smoke.native-aot.quote")]
[RequestRoute("portia-smoke", "requests", "native-aot", "quote")]
[RequestTransport("callable")]
sealed record SmokeQuote(
    [property: System.ComponentModel.Description("Exact decimal string greater than 1 and at most 2.")] DecimalString Amount,
    [property: System.ComponentModel.Description("Optional exact decimal string of at most 10.")] DecimalString? Limit = null
) : IRequest<DecimalString>, IReadOnlyRequest;

sealed class SmokeQuoteHandler : IRequestHandler<SmokeQuote, DecimalString>
{
    public ValueTask<Result<DecimalString>> HandleAsync(IRequestContext<SmokeQuote> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<DecimalString>.Success(context.Request.Amount));
}

sealed class SmokeQuoteGuard : IRequestGuard<SmokeQuote>
{
    public ValueTask<Result> GuardAsync(IRequestContext<SmokeQuote> context, CancellationToken ct) =>
        ValueTask.FromResult(context.Request is { Amount.Value: <= 1 or > 2 } or { Limit.Value: > 10 }
            ? Result.Failure(RequestError.Validation("The quote amount or limit is outside the accepted bounds."))
            : Result.Success);
}

[Discriminator("portia.smoke.native-aot.page")]
[RequestRoute("portia-smoke", "requests", "native-aot", "page")]
[RequestTransport("callable")]
sealed record SmokePage(PageRequest Page) : IRequest<Page<string>>, IReadOnlyRequest;

sealed class SmokePageHandler : IRequestHandler<SmokePage, Page<string>>
{
    static readonly string[] Items = ["first", "second"];

    public ValueTask<Result<Page<string>>> HandleAsync(IRequestContext<SmokePage> context, CancellationToken ct) =>
        ValueTask.FromResult(SnapshotPaging.ReadPage("native@1", Items, context.Request.Page));
}

[Discriminator("portia.smoke.native-aot.schedule")]
[RequestRoute("portia-smoke", "requests", "native-aot", "schedule")]
[RequestTransport("callable")]
sealed record SmokeSchedule(
    [property: JsonPropertyName("plan")] string Mode,
    string? Schedule = null) :
    IRequest<string>;

sealed class SmokeScheduleHandler : IRequestHandler<SmokeSchedule, string>
{
    public ValueTask<Result<string>> HandleAsync(IRequestContext<SmokeSchedule> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<string>.Success(context.Request.Mode));
}

sealed class SmokeScheduleGuard : IRequestGuard<SmokeSchedule>
{
    const string Scheduled = "scheduled";
    const string Nonblank = @"[^\u0009-\u000D\u0020\u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000]";

    public ValueTask<Result> GuardAsync(IRequestContext<SmokeSchedule> context, CancellationToken ct) =>
        ValueTask.FromResult(context.Request.Mode == Scheduled && string.IsNullOrWhiteSpace(context.Request.Schedule)
            ? Result.Failure(RequestError.Validation("Scheduled jobs require a nonblank schedule."))
            : Result.Success);

    internal static void Describe(OpenApiDocument document)
    {
        if (!document.Paths.TryGetValue("/smoke-schedule", out var path) ||
            path.Operations?.TryGetValue(HttpMethod.Post, out var operation) != true ||
            operation?.RequestBody?.Content is not { } content ||
            !content.TryGetValue("application/json", out var body) || body is not OpenApiMediaType { Schema: { } shape } media)
        {
            return;
        }

        media.Schema = new OpenApiSchema
        {
            AllOf = [shape],
            If = new OpenApiSchema
            {
                Required = new HashSet<string>(StringComparer.Ordinal) { "plan" },
                Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                {
                    ["plan"] = new OpenApiSchema { Const = Scheduled }
                }
            },
            Then = new OpenApiSchema
            {
                Required = new HashSet<string>(StringComparer.Ordinal) { "schedule" },
                Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                {
                    ["schedule"] = new OpenApiSchema { Type = JsonSchemaType.String, Pattern = Nonblank }
                }
            }
        };
    }
}

sealed record SmokeRename(int Id, string Name) : IRequest;

sealed record SmokeArchive(int Id) : IRequest;

sealed class SmokeRenameHandler : IRequestHandler<SmokeRename>
{
    public ValueTask<Result> HandleAsync(IRequestContext<SmokeRename> context, CancellationToken ct) =>
        ValueTask.FromResult(context.Request.Id == 1 && context.Request.Name == "Native"
            ? Result.Success
            : Result.Failure(RequestError.Validation("Unexpected native case values.")));
}

sealed class SmokeArchiveHandler : IRequestHandler<SmokeArchive>
{
    public ValueTask<Result> HandleAsync(IRequestContext<SmokeArchive> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

[Discriminator("portia.smoke.native-aot.create")]
[RequestRoute("portia-smoke", "requests", "native-aot", "create")]
[RequestTransport("callable")]
sealed record SmokeCreate(bool Repeated) :
    IRequest<PortiaCreateOutcome<SmokeResource>>;

sealed record SmokeResource(string Id);

sealed class SmokeCreateHandler : IRequestHandler<SmokeCreate, PortiaCreateOutcome<SmokeResource>>
{
    public ValueTask<Result<PortiaCreateOutcome<SmokeResource>>> HandleAsync(
        IRequestContext<SmokeCreate> context,
        CancellationToken ct
    )
    {
        var resource = new SmokeResource("1");
        var outcome = context.Request.Repeated
            ? PortiaCreateOutcome<SmokeResource>.Repeated(resource)
            : PortiaCreateOutcome<SmokeResource>.Created(resource);
        return ValueTask.FromResult(Result<PortiaCreateOutcome<SmokeResource>>.Success(outcome));
    }
}

[Discriminator("portia.smoke.native-aot.replace")]
[RequestRoute("portia-smoke", "requests", "native-aot", "replace")]
[RequestTransport("callable")]
sealed record SmokeReplace(string Resource) : IRequest<PortiaCreateOutcome<SmokeResource>>;

sealed class SmokeReplaceHandler : IRequestHandler<SmokeReplace, PortiaCreateOutcome<SmokeResource>>
{
    public ValueTask<Result<PortiaCreateOutcome<SmokeResource>>> HandleAsync(
        IRequestContext<SmokeReplace> context,
        CancellationToken ct
    ) =>
        ValueTask.FromResult(Result<PortiaCreateOutcome<SmokeResource>>.Success(
            PortiaCreateOutcome<SmokeResource>.Replaced(new SmokeResource(context.Request.Resource))));
}

interface ISmokeRequest : IRequestBase;

sealed class SmokeRequestGuard(SmokeGuardProbe probe) : IRequestGuard<ISmokeRequest>
{
    public ValueTask<Result> GuardAsync(IRequestContext<ISmokeRequest> context, CancellationToken ct)
    {
        probe.Record();
        return ValueTask.FromResult(Result.Success);
    }
}

sealed class SmokeGuardProbe
{
    int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public void Record() => _ = Interlocked.Increment(ref _calls);
}

[Discriminator("smoke.catalog.changed", 1)]
sealed record SmokeCatalogChanged : DomainEvent;

[Discriminator("smoke.catalog.confirmed", 1)]
sealed record SmokeCatalogConfirmed : DomainEvent;

[Discriminator("smoke.binding")]
[RequestRoute("public", "smoke", "binding", "read")]
[RequestTransport("callable")]
sealed class SmokeBinding(int a, int b) : IRequest<string>
{
    public int B { get; } = b;
    public int A { get; } = a;
}

sealed class SmokeBindingHandler : IRequestHandler<SmokeBinding, string>
{
    public ValueTask<Result<string>> HandleAsync(IRequestContext<SmokeBinding> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<string>.Success($"{context.Request.A},{context.Request.B}"));
}

interface ISmokeProjection
{
    void Append(ProjectionWriteBatch batch, string marker);
}

sealed class SmokeProjectionStore : InMemoryProjectionStore, ISmokeProjection
{
    public string Events { get; private set; } = "";

    public void Append(ProjectionWriteBatch batch, string marker)
    {
        var previous = Events;
        StageWrite(batch, () => Events += marker, () => Events = previous);
    }
}

sealed class SmokeProjector(ISmokeProjection store)
    : IProjectorHandler<SmokeCatalogChanged>, IProjectorHandler<SmokeCatalogConfirmed>
{
    public ValueTask<Result> HandleAsync(IProjectorContext<SmokeCatalogChanged> context, CancellationToken ct)
    {
        store.Append(context.Batch, "O");
        return ValueTask.FromResult(Result.Success);
    }

    public ValueTask<Result> HandleAsync(IProjectorContext<SmokeCatalogConfirmed> context, CancellationToken ct)
    {
        store.Append(context.Batch, "C");
        return ValueTask.FromResult(Result.Success);
    }
}

sealed class SmokeReactor(List<string> effects)
    : IBatchReactorHandler<SmokeCatalogChanged>, IReactorHandler<SmokeCatalogConfirmed>
{
    public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<SmokeCatalogChanged>> contexts, CancellationToken ct)
    {
        effects.Add($"changed:{contexts.Count}");
        return ValueTask.FromResult(Result.Success);
    }

    public ValueTask<Result> HandleAsync(IReactorContext<SmokeCatalogConfirmed> context, CancellationToken ct)
    {
        if (context.CreateEffectId("confirm") == default)
            throw new InvalidOperationException("The native reactor did not receive its stable effect identity.");

        effects.Add("confirmed");
        return ValueTask.FromResult(Result.Success);
    }
}

sealed record SmokeVersioned<T>(T Item) where T : class
{
    public required T Version { get; init; }
}
