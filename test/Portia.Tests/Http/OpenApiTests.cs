using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;

namespace Cntryl.Portia;

/// <summary>End-to-end Microsoft OpenAPI document coverage.</summary>
public sealed class OpenApiTests : IAsyncDisposable
{
    WebApplication? _app;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>Converter-backed collections retain their application-declared wire shape in both documents.</summary>
    [Fact]
    public async Task ShouldDescribeConvertedCollectionsGivenEveryContractPosition()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia().AddHttp(options =>
                options.OpenApiSchemaType = type => type switch
                {
                    var value when value == typeof(OpenApiSelectionList) => typeof(OpenApiSelection[]),
                    var value when value == typeof(OpenApiRootSelectionRequest) => typeof(OpenApiSelection[]),
                    var value when value == typeof(OpenApiSelection) => typeof(OpenApiSelectionSchema),
                    _ => null
                })
            .AddRequestHandler<OpenApiConvertedHandler>();
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();
        _ = _app.MapPortiaPost<OpenApiConvertedRequest, OpenApiSelectionList>("/converted");
        await _app.StartAsync(TestContext.Current.CancellationToken);
        using var client = _app.GetTestClient();
        using var response = await client.PostAsync("/converted", new StringContent(
            """{"payload":{"items":[{"item_id":"item-1","revision":2,"next":{"item_id":"child","revision":3}}],"optional_items":null}}""",
            Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        // Act
        using var actual = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal("item-1", actual.RootElement[0].GetProperty("item_id").GetString());
        Assert.Equal(3, actual.RootElement[0].GetProperty("next").GetProperty("revision").GetInt64());

        foreach (var format in new[] { "json", "yml" })
        {
            var settings = new OpenApiReaderSettings();
            settings.AddYamlReader();
            var rawDocument = await client.GetStringAsync("/openapi/v1." + format, TestContext.Current.CancellationToken);
            var parsed = OpenApiDocument.Parse(rawDocument,
                format == "yml" ? "yaml" : "json", settings);
            Assert.Empty(parsed.Diagnostic!.Errors);
            var operation = parsed.Document!.Paths!["/converted"].Operations![HttpMethod.Post];
            var envelope = operation.RequestBody!.Content!["application/json"].Schema!.Properties!["payload"];
            Assert.Contains("items", envelope.Required!);
            Assert.DoesNotContain("optional_items", envelope.Required!);
            var required = envelope.Properties!["items"];
            Assert.Equal(JsonSchemaType.Array, required.Type);
            var optional = envelope.Properties["optional_items"];
            Assert.Equal(JsonSchemaType.Array | JsonSchemaType.Null, optional.Type);
            var result = operation.Responses!["200"].Content!["application/json"].Schema!;
            Assert.Equal(JsonSchemaType.Array, result.Type);

            foreach (var collection in new[] { required, optional, result })
            {
                Assert.True(collection.Type!.Value.HasFlag(JsonSchemaType.Array));
                var item = collection.Items!;
                Assert.False(item.Type?.HasFlag(JsonSchemaType.Null) ?? false,
                    $"type={item.Type}, anyOf={item.AnyOf?.Count ?? 0}, allOf={item.AllOf?.Count ?? 0}");
                Assert.DoesNotContain(item.AnyOf ?? [], schema => schema.Type == JsonSchemaType.Null);
                Assert.Equal(JsonSchemaType.String, item.Properties!["item_id"].Type);
                Assert.True(item.Properties["revision"].Type!.Value.HasFlag(JsonSchemaType.Integer));
                var next = item.Properties["next"];
                Assert.Contains(next.AnyOf!, schema => schema.Type == JsonSchemaType.Null);
                Assert.Contains(next.AnyOf!, schema => schema is OpenApiSchemaReference);
            }
        }
    }

    /// <summary>Collection nullability metadata applies to mapped and ordinary collection elements.</summary>
    [Theory]
    [InlineData("json")]
    [InlineData("yml")]
    public async Task ShouldPreserveNullabilityGivenMappedAndDeclaredCollectionElements(string format)
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia().AddHttp(options =>
            {
                options.OpenApiSchemaType = type => type == typeof(OpenApiSelection)
                    ? typeof(OpenApiSelectionSchema)
                    : null;
                options.OpenApiSchemaCollectionElementIsNullable = (contractType, elementType) =>
                    elementType == typeof(OpenApiSelection) &&
                    (contractType == typeof(List<OpenApiSelection>) ||
                     contractType == typeof(Dictionary<string, OpenApiSelection>)) ||
                    contractType == typeof(List<string>) && elementType == typeof(string)
                        ? true
                        : null;
            })
            .AddRequestHandler<OpenApiCollectionNullabilityHandler>();
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();
        _ = _app.MapPortiaPost<OpenApiCollectionNullabilityRequest, OpenApiMappedCollectionNullability>(
            "/collection-nullability");
        await _app.StartAsync(TestContext.Current.CancellationToken);
        using var client = _app.GetTestClient();

        var settings = new OpenApiReaderSettings();
        settings.AddYamlReader();
        var serialized = await client.GetStringAsync("/openapi/v1." + format, TestContext.Current.CancellationToken);

        // Act
        var parsed = OpenApiDocument.Parse(serialized, format == "yml" ? "yaml" : "json", settings);

        // Assert
        Assert.Empty(parsed.Diagnostic!.Errors);
        var operation = parsed.Document!.Paths!["/collection-nullability"].Operations![HttpMethod.Post];
        var request = operation.RequestBody!.Content!["application/json"].Schema!.Properties!["payload"];
        var result = operation.Responses!["200"].Content!["application/json"].Schema!;

        foreach (var envelope in new[] { request, result })
        {
            Assert.True(envelope.Properties!["items"].Items!.Type!.Value.HasFlag(JsonSchemaType.Null));
            Assert.True(envelope.Properties["values"].AdditionalProperties!.Type!.Value.HasFlag(JsonSchemaType.Null));
            Assert.True(envelope.Properties["labels"].Items!.Type!.Value.HasFlag(JsonSchemaType.Null));
        }
    }

    /// <summary>Mapped request and nullable response roots retain their runtime array contract.</summary>
    [Fact]
    public async Task ShouldSerializeAndDescribeRootsGivenMappedRequestAndResponse()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia().AddHttp(options => options.OpenApiSchemaType = type => type switch
        {
            var value when value == typeof(OpenApiSelectionList) => typeof(OpenApiSelection[]),
            var value when value == typeof(OpenApiRootSelectionRequest) => typeof(OpenApiSelection[]),
            var value when value == typeof(OpenApiSelection) => typeof(OpenApiSelectionSchema),
            _ => null
        }).AddRequestHandler<OpenApiRootSelectionHandler>();
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();
        _ = _app.MapPortiaPost<OpenApiRootSelectionRequest, OpenApiSelectionList?>("/converted-root", configure =>
            configure.Accepts<OpenApiRootSelectionRequest>("application/json").OnBind(async (context, ct) =>
            {
                var json =
                    context.RequestServices.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
                var request = await JsonSerializer.DeserializeAsync(context.Request.Body,
                    json.GetTypeInfo<OpenApiRootSelectionRequest>(), ct);
                return request ?? throw new JsonException("The test request body was null.");
            }));
        await _app.StartAsync(TestContext.Current.CancellationToken);
        using var client = _app.GetTestClient();
        using var response = await client.PostAsync("/converted-root", new StringContent(
            """[{"item_id":"item-1","revision":2,"next":null}]""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        // Act
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal("item-1", payload.RootElement[0].GetProperty("item_id").GetString());

        foreach (var format in new[] { "json", "yml" })
        {
            var settings = new OpenApiReaderSettings();
            settings.AddYamlReader();
            var raw = await client.GetStringAsync("/openapi/v1." + format, TestContext.Current.CancellationToken);
            var parsed = OpenApiDocument.Parse(raw, format == "yml" ? "yaml" : "json", settings);
            Assert.Empty(parsed.Diagnostic!.Errors);
            var operation = parsed.Document!.Paths!["/converted-root"].Operations![HttpMethod.Post];
            Assert.Equal(JsonSchemaType.Array,
                operation.RequestBody!.Content!["application/json"].Schema!.Type);
            Assert.Equal(JsonSchemaType.Array | JsonSchemaType.Null,
                operation.Responses!["200"].Content!["application/json"].Schema!.Type);
        }
    }

    /// <summary>Invalid mappings fail document generation clearly and do not poison its cache.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectMappingGivenInvalidSchemaMapping(bool missingMetadata)
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia().AddHttp(options => options.OpenApiSchemaType = type =>
                type == typeof(OpenApiSelectionList)
                    ? missingMetadata ? typeof(OpenApiMissingRepresentation) : typeof(OpenApiSelection[])
                    : !missingMetadata && type == typeof(OpenApiSelection[])
                        ? typeof(OpenApiSelectionList)
                        : null)
            .AddRequestHandler<OpenApiConvertedHandler>();
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();
        _ = _app.MapPortiaPost<OpenApiConvertedRequest, OpenApiSelectionList>("/converted");
        await _app.StartAsync(TestContext.Current.CancellationToken);

        // Act
        using var client = _app.GetTestClient();

        // Assert
        foreach (var format in new[] { "json", "yml" })
        {
            if (missingMetadata)
                _ = await Assert.ThrowsAsync<NotSupportedException>(() =>
                    client.GetStringAsync("/openapi/v1." + format, TestContext.Current.CancellationToken));
            else
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    client.GetStringAsync("/openapi/v1." + format, TestContext.Current.CancellationToken));
                Assert.Contains("Cyclic OpenAPI schema type mapping", error.Message, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>HTTP activation never replaces the application's global ASP.NET JSON policy.</summary>
    [Fact]
    public void ShouldLeaveJsonOptionsOwnedByApplicationGivenAspNetCoreJsonOptions()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.Configure<JsonOptions>(options => options.SerializerOptions.WriteIndented = true);
        _ = services.AddPortia().ConfigureJson(options => options.WriteIndented = false).AddHttp();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        Assert.True(provider.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions.WriteIndented);
        Assert.False(provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json).WriteIndented);
    }

    /// <summary>Portia schemas describe its payloads while ordinary endpoints retain their own contract.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDescribeContractsSeparatelyGivenPortiaSerializerContracts(bool customizeMoney)
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.Configure<JsonOptions>(options =>
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
        _ = builder.Services.AddPortia().AddHttp(options => options.OpenApiSchemaType = type =>
                customizeMoney && type == typeof(HttpMoney) ? typeof(string) : null)
            .AddRequestHandler<OpenApiContractHandler>()
            .AddRequestHandler<OpenApiContractStreamHandler>()
            .ConfigureJson(options =>
            {
                options.Converters.Add(new JsonStringEnumConverter<DayOfWeek>());
                options.Converters.Add(new OpenApiMoneyConverter());
            });
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();
        _ = _app.MapPortiaPost<OpenApiContractRequest, OpenApiContractNode>("/contract")
            .WithMetadata(new ProducesResponseTypeMetadata(
                StatusCodes.Status400BadRequest, typeof(string), ["text/plain"]));
        _ = _app.MapPortiaGetStream<OpenApiContractStream, OpenApiContractNode>("/contract-stream");
        _ = _app.MapGet("/ordinary-contract",
            () => new OpenApiContractNode("ordinary", "explicit", DayOfWeek.Monday, new HttpMoney("USD", 42),
                Uuid.CreateVersion4(), null));
        await _app.StartAsync(TestContext.Current.CancellationToken);
        using var client = _app.GetTestClient();
        using var response = await client.PostAsync("/contract", new StringContent(
            """{"payload":{"display_name":"nested","wire-name":"explicit","day_value":"Monday","custom_value":"42","team_id":"21f7f8de-8051-5b89-8680-0195ef798b6a","parent_team_id":null,"next_node":{"display_name":"child","wire-name":"child","day_value":"Tuesday","custom_value":"43","team_id":"6ba7b811-9dad-11d1-80b4-00c04fd430c8","parent_team_id":null}}}""",
            Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        // Act
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal("nested", payload.RootElement.GetProperty("display_name").GetString());
        Assert.Equal("42", payload.RootElement.GetProperty("custom_value").GetString());
        using var stream = JsonDocument.Parse(await client.GetStringAsync("/contract-stream", TestContext.Current.CancellationToken));
        Assert.Equal("stream", stream.RootElement[0].GetProperty("display_name").GetString());
        using var ordinary = JsonDocument.Parse(await client.GetStringAsync("/ordinary-contract", TestContext.Current.CancellationToken));
        Assert.Equal("ordinary", ordinary.RootElement.GetProperty("displayName").GetString());

        foreach (var format in new[] { "json", "yml" })
        {
            var settings = new OpenApiReaderSettings();
            settings.AddYamlReader();
            var serialized = await client.GetStringAsync("/openapi/v1." + format, TestContext.Current.CancellationToken);
            var parsed = OpenApiDocument.Parse(serialized,
                format == "yml" ? "yaml" : "json", settings);
            Assert.Empty(parsed.Diagnostic!.Errors);
            var document = parsed.Document!;
            var operation = document.Paths!["/contract"].Operations![HttpMethod.Post];
            Assert.Equal(JsonSchemaType.String, operation.Responses!["400"].Content!["text/plain"].Schema!.Type);
            var result = operation.Responses!["200"].Content!["application/json"].Schema!;
            var body = operation.RequestBody!.Content!["application/json"].Schema!.Properties!["payload"];
            var item =
                document.Paths["/contract-stream"].Operations![HttpMethod.Get].Responses!["200"].Content![
                    "application/json"].Schema!.Items!;

            foreach (var schema in new[] { result, body, item })
            {
                Assert.Contains("display_name", schema.Properties!.Keys);
                Assert.Contains("wire-name", schema.Properties.Keys);
                Assert.Contains("display_name", schema.Required!);
                Assert.Contains(schema.Properties["day_value"].Enum!, value => value!.GetValue<string>() == "Monday");
                Assert.Equal(customizeMoney ? JsonSchemaType.String : (JsonSchemaType?)null,
                    schema.Properties["custom_value"].Type);
                Assert.Equal(JsonSchemaType.String, schema.Properties["team_id"].Type);
                Assert.Equal("uuid", schema.Properties["team_id"].Format);
                var candidateApplicationIds = schema.Properties["candidate_application_ids"];
                Assert.Equal(JsonSchemaType.Array, candidateApplicationIds.Type);
                Assert.Equal(JsonSchemaType.String, candidateApplicationIds.Items!.Type);
                Assert.Equal("uuid", candidateApplicationIds.Items.Format);
                Assert.True(schema.Properties["parent_team_id"].Type!.Value.HasFlag(JsonSchemaType.String));
                Assert.True(schema.Properties["parent_team_id"].Type!.Value.HasFlag(JsonSchemaType.Null));
                Assert.Equal("uuid", schema.Properties["parent_team_id"].Format);
                var operatorUserId = schema.Properties["operator_user_id"];
                Assert.True(operatorUserId.Type.HasValue, serialized);
                Assert.True(operatorUserId.Type.Value.HasFlag(JsonSchemaType.String));
                Assert.True(operatorUserId.Type!.Value.HasFlag(JsonSchemaType.Null));
                Assert.Equal("uuid", operatorUserId.Format);
                var child = schema.Properties["next_node"];
                Assert.True(child.Type!.Value.HasFlag(JsonSchemaType.Null));
                Assert.Contains("display_name", child.Properties!.Keys);
                Assert.Contains("display_name", child.Properties["next_node"].Properties!.Keys);
            }


            if (format == "json")
            {
                using var raw = JsonDocument.Parse(serialized);
                var operatorSchema = raw.RootElement.GetProperty("components").GetProperty("schemas")
                    .EnumerateObject().Select(component => component.Value)
                    .First(schema => schema.TryGetProperty("properties", out var properties) &&
                                     properties.TryGetProperty("operator_user_id", out _))
                    .GetProperty("properties").GetProperty("operator_user_id");
                Assert.True(new HashSet<string>(operatorSchema.GetProperty("type").EnumerateArray()
                    .Select(item => item.GetString()!), StringComparer.Ordinal).SetEquals(["string", "null"]));
                Assert.Equal("uuid", operatorSchema.GetProperty("format").GetString());
                Assert.True(operatorSchema.TryGetProperty("default", out var declaredDefault), serialized);
                Assert.Equal(JsonValueKind.Null, declaredDefault.ValueKind);
            }

            var appSchema =
                document.Paths["/ordinary-contract"].Operations![HttpMethod.Get].Responses!["200"].Content![
                    "application/json"].Schema!;
            Assert.Contains("displayName", appSchema.Properties!.Keys);
            Assert.DoesNotContain("display_name", appSchema.Properties.Keys);
        }
    }

    /// <summary>Both zero-configuration routes serve equivalent valid OpenAPI 3.1 documents.</summary>
    [Fact]
    public async Task ShouldServeEquivalentOpenApi31DocumentsGivenPortiaApplicationWhenJsonAndYamlAreRequested()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddFrameworkTests();
        _ = builder.Services.AddPortia().AddHttp();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _ = builder.Services.AddAntiforgery();
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();

        var group = _app.MapGroup("/api").WithTags("orders");
        _ = group.MapPortiaPost<HttpCreateOrder, Uuid>("/orders")
            .WithSummary("Create an order")
            .WithDescription("Creates one order.");
        _ = group.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}", endpoint => endpoint
            .Parameter<Uuid>("widget_id", PortiaHttpParameterLocation.Route)
            .Parameter<bool>("archived", PortiaHttpParameterLocation.Header, false)
            .OnBind(http => new HttpGetWidget(
                Uuid.Parse((string)http.Request.RouteValues["widget_id"]!, CultureInfo.InvariantCulture)))
            .Produces(StatusCodes.Status302Found)
            .OnResult((_, result) => result.IsSuccess ? Results.Redirect("/widgets/current") : null));
        _ = group.MapPortiaPost<HttpOptionalBody, string>("/upload", endpoint => endpoint
            .Accepts<Stream>("application/octet-stream")
            .OnBind(_ => new HttpOptionalBody())
            .Produces<Stream>(StatusCodes.Status200OK, "application/octet-stream")
            .Produces(StatusCodes.Status400BadRequest)
            .OnResult((_, result) => result.IsSuccess ? Results.Stream(Stream.Null) : null));
        _ = group.MapPortiaPost<HttpUpdateWidget, string>("/widgets/{widget_id}/update", endpoint => endpoint
            .FromQuery(x => x.DryRun));
        _ = group.MapPortiaPost<HttpSendPing>("/ping");
        _ = group.MapPortiaPost<HttpGuardedQueueAction>("/guarded-queue", endpoint => endpoint
            .Produces(StatusCodes.Status302Found)
            .OnResult((_, result) => result.IsSuccess ? Results.Redirect("/done") : null));
        _ = group.MapPortiaGetStream<HttpListWidgets, string>("/widgets");
        _ = group.MapPortiaGetSse<HttpListWidgets, string>("/widget-events").ExcludeFromDescription();
        _ = _app.MapGet("/health", () => Results.Ok(new { status = "ok" })).WithName("health");
        await _app.StartAsync(TestContext.Current.CancellationToken);

        using var client = _app.GetTestClient();
        var jsonResponse = await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

        // Act
        var yamlResponse = await client.GetAsync("/openapi/v1.yml", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, jsonResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, yamlResponse.StatusCode);

        var json = await jsonResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var yaml = await yamlResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var jsonResult = OpenApiDocument.Parse(json, "json", new OpenApiReaderSettings());
        var yamlSettings = new OpenApiReaderSettings();
        yamlSettings.AddYamlReader();
        var yamlResult = OpenApiDocument.Parse(yaml, "yaml", yamlSettings);
        var jsonDiagnostic = Assert.IsType<OpenApiDiagnostic>(jsonResult.Diagnostic);
        var yamlDiagnostic = Assert.IsType<OpenApiDiagnostic>(yamlResult.Diagnostic);
        var jsonDocument = Assert.IsType<OpenApiDocument>(jsonResult.Document);
        var yamlDocument = Assert.IsType<OpenApiDocument>(yamlResult.Document);
        Assert.Empty(jsonDiagnostic.Errors);
        Assert.Empty(yamlDiagnostic.Errors);
        Assert.Equal(OpenApiSpecVersion.OpenApi3_1, jsonDiagnostic.SpecificationVersion);
        Assert.Equal(OpenApiSpecVersion.OpenApi3_1, yamlDiagnostic.SpecificationVersion);
        Assert.Equal(jsonDocument.Paths.Keys.Order(), yamlDocument.Paths.Keys.Order());
        var yamlCreate = yamlDocument.Paths["/api/orders"].Operations![HttpMethod.Post];
        var yamlResponses = yamlCreate.Responses!;

        foreach (var status in new[] { "400", "403", "404", "409", "413", "415", "500" })
            Assert.IsType<OpenApiResponseReference>(yamlResponses[status]);

        Assert.IsType<OpenApiResponseReference>(yamlResponses["401"]);
        Assert.Equal(2, yamlDocument.Components!.Responses!.Count);
        var yamlUpload = yamlDocument.Paths["/api/upload"].Operations![HttpMethod.Post];
        Assert.IsType<OpenApiResponse>(yamlUpload.Responses!["400"]);
        Assert.Null(yamlUpload.Responses["400"].Content);

        using var raw = JsonDocument.Parse(json);
        Assert.Equal("3.1.2", raw.RootElement.GetProperty("openapi").GetString());
        var paths = raw.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/orders", out var createPath), json);
        var create = createPath.GetProperty("post");
        Assert.Equal("httpCreateOrder", create.GetProperty("operationId").GetString());
        Assert.Equal("Create an order", create.GetProperty("summary").GetString());
        Assert.True(create.GetProperty("requestBody").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("properties").TryGetProperty("lines", out _));
        var get = paths.GetProperty("/api/widgets/{widget_id}").GetProperty("get");
        var widgetId = Assert.Single(get.GetProperty("parameters").EnumerateArray(), parameter =>
            parameter.GetProperty("name").GetString() == "widget_id" &&
            parameter.GetProperty("in").GetString() == "path");
        Assert.Equal("string", widgetId.GetProperty("schema").GetProperty("type").GetString());
        Assert.Equal("uuid", widgetId.GetProperty("schema").GetProperty("format").GetString());
        Assert.Contains(get.GetProperty("parameters").EnumerateArray(), parameter =>
            parameter.GetProperty("name").GetString() == "archived" &&
            parameter.GetProperty("in").GetString() == "header" &&
            (!parameter.TryGetProperty("required", out var required) || !required.GetBoolean()));
        var getResponses = get.GetProperty("responses");
        Assert.True(getResponses.TryGetProperty("302", out _));
        Assert.False(getResponses.TryGetProperty("200", out _));
        var createContent = create.GetProperty("requestBody").GetProperty("content");
        Assert.False(createContent.TryGetProperty("application/x-www-form-urlencoded", out _));
        var updateContent = paths.GetProperty("/api/widgets/{widget_id}/update").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content");

        foreach (var mediaType in new[]
                     { "application/json", "application/x-www-form-urlencoded", "multipart/form-data" })
        {
            var schema = updateContent.GetProperty(mediaType).GetProperty("schema");
            var properties = schema.GetProperty("properties");
            Assert.True(properties.TryGetProperty("quantity", out _), mediaType);
            Assert.False(properties.TryGetProperty("dry_run", out _), mediaType);
            var required = schema.GetProperty("required").EnumerateArray()
                .Select(item => item.GetString()).ToArray();
            Assert.Contains("name", required);
            Assert.Contains("quantity", required);

            if (mediaType == "application/json")
                Assert.Contains("active", required);
            else
                Assert.DoesNotContain("active", required);
        }


        var dryRun = Assert.Single(paths.GetProperty("/api/widgets/{widget_id}/update").GetProperty("post")
                .GetProperty("parameters").EnumerateArray(),
            parameter => parameter.GetProperty("name").GetString() == "dry_run");
        Assert.Equal("query", dryRun.GetProperty("in").GetString());
        Assert.False(dryRun.TryGetProperty("required", out var dryRunRequired) && dryRunRequired.GetBoolean());
        Assert.Equal("boolean", dryRun.GetProperty("schema").GetProperty("type").GetString());
        var uploadOperation = paths.GetProperty("/api/upload").GetProperty("post");
        var upload = uploadOperation.GetProperty("requestBody");
        var binary = upload.GetProperty("content").GetProperty("application/octet-stream").GetProperty("schema");
        Assert.Equal("string", binary.GetProperty("type").GetString());
        Assert.Equal("binary", binary.GetProperty("format").GetString());
        var explicitBadRequest = uploadOperation.GetProperty("responses").GetProperty("400");
        Assert.False(explicitBadRequest.TryGetProperty("$ref", out _));
        Assert.False(explicitBadRequest.TryGetProperty("content", out _));
        var binaryResponse = uploadOperation.GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/octet-stream").GetProperty("schema");
        Assert.Equal("string", binaryResponse.GetProperty("type").GetString());
        Assert.Equal("binary", binaryResponse.GetProperty("format").GetString());
        Assert.True(paths.GetProperty("/api/ping").GetProperty("post").GetProperty("responses")
            .TryGetProperty("202", out _));
        var guardedQueue = paths.GetProperty("/api/guarded-queue").GetProperty("post");
        Assert.False(guardedQueue.GetProperty("responses").TryGetProperty("202", out _));
        Assert.True(guardedQueue.GetProperty("responses").TryGetProperty("302", out _));
        Assert.DoesNotContain(guardedQueue.TryGetProperty("parameters", out var guardedParameters)
            ? guardedParameters.EnumerateArray().ToArray()
            : [], parameter => parameter.GetProperty("name").GetString() == "Prefer");
        var responses = create.GetProperty("responses");
        var createdId = responses.GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");
        Assert.Equal("string", createdId.GetProperty("type").GetString());
        Assert.Equal("uuid", createdId.GetProperty("format").GetString());
        const string problemRef = "#/components/responses/CntrylPortiaHttpProblemResponse";
        const string unauthorizedRef = "#/components/responses/CntrylPortiaHttpUnauthorizedResponse";

        foreach (var path in paths.EnumerateObject()
                     .Where(path => path.Name.StartsWith("/api/", StringComparison.Ordinal)))
        {
            foreach (var operation in path.Value.EnumerateObject())
            {
                var operationResponses = operation.Value.GetProperty("responses");

                foreach (var status in new[] { "400", "403", "404", "409", "413", "415", "500" })
                {
                    if (path.Name == "/api/upload" && status == "400")
                        continue;

                    Assert.Equal(
                        problemRef,
                        operationResponses.GetProperty(status).GetProperty("$ref").GetString());
                }


                Assert.Equal(
                    unauthorizedRef,
                    operationResponses.GetProperty("401").GetProperty("$ref").GetString());
            }
        }



        foreach (var status in new[] { "400", "403", "404", "409", "413", "415", "500" })
            Assert.Equal(problemRef, responses.GetProperty(status).GetProperty("$ref").GetString());

        Assert.Equal(unauthorizedRef, responses.GetProperty("401").GetProperty("$ref").GetString());
        var componentResponses = raw.RootElement.GetProperty("components").GetProperty("responses");
        Assert.Equal(2, componentResponses.EnumerateObject().Count());
        var problem = componentResponses.GetProperty("CntrylPortiaHttpProblemResponse");
        Assert.Equal("Error", problem.GetProperty("description").GetString());
        var problemSchema = problem.GetProperty("content").GetProperty("application/problem+json")
            .GetProperty("schema");
        Assert.True(problemSchema.GetProperty("properties").TryGetProperty("status", out _));
        Assert.True(problemSchema.GetProperty("properties").TryGetProperty("detail", out _));
        Assert.False(problemSchema.GetProperty("properties").TryGetProperty("message", out _));
        var problemHeaders = problem.GetProperty("headers");
        Assert.True(problemHeaders.TryGetProperty(ResultHttpExtensions.TransientHeaderName, out var problemTransient));
        Assert.False(problemTransient.TryGetProperty("required", out var problemHeaderRequired) &&
                     problemHeaderRequired.GetBoolean());
        Assert.True(problem.GetProperty("content")
            .TryGetProperty("application/problem+json", out _));
        var unauthorized = componentResponses.GetProperty("CntrylPortiaHttpUnauthorizedResponse");
        Assert.Equal("Unauthorized", unauthorized.GetProperty("description").GetString());
        Assert.False(unauthorized.TryGetProperty("content", out _));
        var unauthorizedHeaders = unauthorized.GetProperty("headers");
        Assert.True(unauthorizedHeaders.GetProperty("WWW-Authenticate").GetProperty("required").GetBoolean());
        Assert.True(unauthorizedHeaders.GetProperty(ResultHttpExtensions.TransientHeaderName)
            .GetProperty("required").GetBoolean());
        Assert.Contains("#/components/responses/CntrylPortiaHttpProblemResponse", yaml, StringComparison.Ordinal);
        Assert.True(paths.TryGetProperty("/health", out _));
        Assert.False(paths.TryGetProperty("/api/widget-events", out _));
    }

    /// <summary>
    ///     Registering HTTP services does not publish the document unless the application maps it.
    /// </summary>
    [Fact]
    public async Task ShouldNotMapEndpointsGivenNoExplicitRequest()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddFrameworkTests();
        _ = builder.Services.AddPortia().AddHttp();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();
        _ = _app.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}");
        await _app.StartAsync(TestContext.Current.CancellationToken);

        using var client = _app.GetTestClient();
        var json = await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);
        var yaml = await client.GetAsync("/openapi/v1.yml", TestContext.Current.CancellationToken);

        // Act
        var widget = await client.GetAsync($"/widgets/{Uuid.CreateVersion4()}", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, json.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, yaml.StatusCode);
        // Publishing the document is independent from whether the application runs.
        Assert.Equal(HttpStatusCode.OK, widget.StatusCode);
    }

    /// <summary>Application-owned components with similar names do not replace Portia error references.</summary>
    [Fact]
    public async Task ShouldAvoidComponentNameCollisionGivenApplicationResponseComponent()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddFrameworkTests();
        builder.Services.Configure<OpenApiOptions>("v1", options => options.AddOperationTransformer((_, context, _) =>
        {
            var components = context.Document!.Components ??= new OpenApiComponents();
            var responses = components.Responses ??= new Dictionary<string, IOpenApiResponse>();
            responses["CntrylPortiaProblem"] = new OpenApiResponse { Description = "Application-owned response." };
            return Task.CompletedTask;
        }));
        _ = builder.Services.AddPortia().AddHttp();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();
        _ = _app.MapPortiaPost<HttpSendPing>("/ping");
        await _app.StartAsync(TestContext.Current.CancellationToken);

        using var client = _app.GetTestClient();
        var raw = await client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

        // Act
        var parsed = OpenApiDocument.Parse(raw, "json", new OpenApiReaderSettings());

        // Assert
        Assert.Empty(parsed.Diagnostic!.Errors);
        using var document = JsonDocument.Parse(raw);
        var responses = document.RootElement.GetProperty("components").GetProperty("responses");
        Assert.Equal("Application-owned response.", responses.GetProperty("CntrylPortiaProblem")
            .GetProperty("description").GetString());
        Assert.True(responses.TryGetProperty("CntrylPortiaHttpProblemResponse", out _));
        var operationResponses = document.RootElement.GetProperty("paths").GetProperty("/ping")
            .GetProperty("post").GetProperty("responses");
        Assert.Equal("#/components/responses/CntrylPortiaHttpProblemResponse",
            operationResponses.GetProperty("400").GetProperty("$ref").GetString());
    }

    /// <summary>A thousand generated operation contracts keep default response output compact.</summary>
    [Fact]
    public async Task ShouldKeepDocumentCompactGivenThousandOperations()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddFrameworkTests();
        _ = builder.Services.AddPortia().AddHttp();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();

        for (var index = 0; index < 1_000; index++)
        {
            var operationId = $"GeneratedOperation{index:D4}";
            _ = _app.MapGet($"/api/operation-{index:D4}", static () => "ok")
                .WithMetadata(new PortiaOpenApiOperation(
                    operationId,
                    typeof(string),
                    NoContent: false,
                    JsonStream: false,
                    ServerSentEvents: false,
                    QueueCapable: false,
                    Parameters: []));
        }

        await _app.StartAsync(TestContext.Current.CancellationToken);
        using var client = _app.GetTestClient();

        // Act
        var response = await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var jsonSize = System.Text.Encoding.UTF8.GetByteCount(json);
        Assert.True(jsonSize < 1_500_000, $"The 1,000-operation document was {jsonSize:N0} bytes.");
        var parsed = OpenApiDocument.Parse(json, "json", new OpenApiReaderSettings());
        Assert.Empty(Assert.IsType<OpenApiDiagnostic>(parsed.Diagnostic).Errors);
        var document = Assert.IsType<OpenApiDocument>(parsed.Document);
        Assert.Equal(1_000, document.Paths.Count);
        Assert.Equal(2, document.Components!.Responses!.Count);

        using var raw = JsonDocument.Parse(json);
        var components = raw.RootElement.GetProperty("components").GetProperty("responses");
        Assert.Equal(2, components.EnumerateObject().Count());

        foreach (var path in raw.RootElement.GetProperty("paths").EnumerateObject())
        {
            var responses = path.Value.GetProperty("get").GetProperty("responses");

            foreach (var status in new[] { "400", "403", "404", "409", "413", "415", "500" })
                Assert.Equal("#/components/responses/CntrylPortiaHttpProblemResponse",
                    responses.GetProperty(status).GetProperty("$ref").GetString());

            Assert.Equal("#/components/responses/CntrylPortiaHttpUnauthorizedResponse",
                responses.GetProperty("401").GetProperty("$ref").GetString());
        }
    }

    /// <summary>
    ///     Explicit HTTP activation composes the document, so an application can
    ///     map it where and how it wants — behind authorization, on an internal path, or on a
    ///     separate port — and still get Portia's operation IDs, parameters and responses.
    /// </summary>
    [Fact]
    public async Task ShouldLetApplicationMapDocumentGivenItsOwnProtectedRoute()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddFrameworkTests();
        _ = builder.Services.AddPortia().AddHttp();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();
        _ = _app.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}");
        _ = _app.MapOpenApi("/internal/openapi/{documentName}.json");
        await _app.StartAsync(TestContext.Current.CancellationToken);

        using var client = _app.GetTestClient();
        var response = await client.GetAsync("/internal/openapi/v1.json", TestContext.Current.CancellationToken);

        // Act
        var document = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var raw = JsonDocument.Parse(document);
        Assert.Equal("3.1.2", raw.RootElement.GetProperty("openapi").GetString());
        Assert.Equal("httpGetWidget", raw.RootElement.GetProperty("paths")
            .GetProperty("/widgets/{widget_id}").GetProperty("get").GetProperty("operationId").GetString());
    }

    /// <summary>
    ///     Without an antiforgery service, default binding rejects form posts, so the document describes
    ///     only JSON for those bodies; an endpoint that disables antiforgery still describes form content.
    /// </summary>
    [Fact]
    public async Task ShouldDescribeFormContentOnlyGivenFormPostsAreAccepted()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddFrameworkTests();
        _ = builder.Services.AddPortia().AddHttp();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();
        _ = _app.MapPortiaPost<HttpOptionalBody, string>("/unguarded");
        _ = _app.MapPortiaPost<HttpUpdateWidget, string>("/opted-out/{widget_id}").DisableAntiforgery();
        await _app.StartAsync(TestContext.Current.CancellationToken);

        var json = await _app.GetTestClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

        using var raw = JsonDocument.Parse(json);
        var paths = raw.RootElement.GetProperty("paths");
        var unguarded = paths.GetProperty("/unguarded").GetProperty("post").GetProperty("requestBody")
            .GetProperty("content");

        // Act
        var optedOut = paths.GetProperty("/opted-out/{widget_id}").GetProperty("post").GetProperty("requestBody")
            .GetProperty("content");

        // Assert
        Assert.True(unguarded.TryGetProperty("application/json", out _), json);
        Assert.False(unguarded.TryGetProperty("application/x-www-form-urlencoded", out _), json);
        Assert.False(unguarded.TryGetProperty("multipart/form-data", out _), json);
        Assert.True(optedOut.TryGetProperty("application/x-www-form-urlencoded", out _), json);
        Assert.True(optedOut.TryGetProperty("multipart/form-data", out _), json);
    }

    /// <summary>Cross-generator operation ID collisions fail document generation deterministically.</summary>
    [Fact]
    public async Task ShouldKeepApplicationRunningGivenCollisionWhenOpenApiDocumentFails()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddFrameworkTests();
        _ = builder.Services.AddPortia().AddHttp();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();
        _ = _app.MapPortiaOpenApi();
        _ = _app.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}");
        _ = _app.MapGet("/ordinary", () => Results.Ok()).WithName("httpGetWidget");

        // Act
        await _app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        var exception =
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _app.GetTestClient().GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken));
        Assert.Contains("operationId 'httpGetWidget' is duplicated", exception.Message, StringComparison.Ordinal);
    }

    // Generated code cannot reach a private nested type, so it has no JSON metadata.
    sealed record OpenApiMissingRepresentation(string Value);
}
