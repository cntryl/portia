using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.OpenApi;

namespace Cntryl.Portia;

/// <summary>Exercises enrichment, isolation, and export for named OpenAPI documents.</summary>
public sealed class OpenApiNamedDocumentTests
{
    /// <summary>ASP.NET's group filter places a Portia endpoint in its namesake document.</summary>
    [Fact]
    public async Task ShouldEnrichGivenGroupedEndpointInNativeNamedDocument()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = CreateBuilder();
        Func<IServiceCollection, string, IServiceCollection> addOpenApi = OpenApiServiceCollectionExtensions.AddOpenApi;
        _ = addOpenApi(builder.Services, "public");
        var portia = builder.Services.AddPortia().AddHttp(ConfigurePortia);
        _ = portia.AddRequestHandler<ContractMetadataHandler>();
        await using var app = builder.Build();
        _ = app.MapPortiaOpenApi();
        _ = app.MapOpenApi("/native-openapi/{documentName}.json");
        _ = app.MapPortiaGet<ContractMetadataRequest, ContractMetadataModel>("/grouped").WithGroupName("public");
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var v1 = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", ct));
        using var named = JsonDocument.Parse(await client.GetStringAsync("/native-openapi/public.json", ct));

        // Assert
        Assert.False(v1.RootElement.GetProperty("paths").TryGetProperty("/grouped", out _));
        var operation = named.RootElement.GetProperty("paths").GetProperty("/grouped").GetProperty("get");
        Assert.True(operation.TryGetProperty("operationId", out var id), "The grouped operation is missing Portia's operation ID.");
        Assert.Equal("contractMetadataRequest", id.GetString());
        Assert.Equal("bearer", named.RootElement.GetProperty("components").GetProperty("securitySchemes")
            .GetProperty("token").GetProperty("scheme").GetString());
    }

    /// <summary>The historical default document remains byte-identical for a single document host.</summary>
    [Fact]
    public async Task ShouldServeHistoricalBytesGivenOnlyDefaultDocument()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = CreateBuilder();
        _ = builder.Services.AddPortia().AddHttp(options =>
            options.OpenApi.ConfigureDocument = document => document.Info.Title = "Portia baseline");
        await using var app = builder.Build();
        _ = app.MapGet("/health", () => Results.Ok()).WithName("health").WithTags("operations");
        _ = app.MapPortiaOpenApi();
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        var document = await client.GetByteArrayAsync("/openapi/v1.json", ct);

        // Assert
        Assert.Equal(Encoding.UTF8.GetBytes("""
            {
              "openapi": "3.1.2",
              "info": {
                "title": "Portia baseline",
                "version": "v1"
              },
              "paths": {
                "/health": {
                  "get": {
                    "tags": [
                      "operations"
                    ],
                    "operationId": "health",
                    "responses": {
                      "200": {
                        "description": "OK"
                      }
                    }
                  }
                }
              },
              "tags": [
                {
                  "name": "operations"
                }
              ]
            }
            """), document);
    }

    /// <summary>Each named document applies native grouping and Portia's full operation and security metadata.</summary>
    [Fact]
    public async Task ShouldServeEnrichedOperationsGivenSeparatelyGroupedDocuments()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateNamedApp();
        _ = app.MapPortiaGet<HttpGetWidget, string>("/public-widgets/{widget_id}")
            .WithName("publicWidget").WithGroupName("public");
        MapPartnerWidget(app);
        _ = app.MapGet("/health", () => Results.Ok()).WithName("sharedHealth");
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var publicDocument = JsonDocument.Parse(await client.GetStringAsync("/openapi/PUBLIC.json", ct));
        using var partnerDocument = JsonDocument.Parse(await client.GetStringAsync("/openapi/partner.json", ct));

        // Assert
        AssertWidgetDocument(publicDocument.RootElement, "public", "publicWidget");
        AssertWidgetDocument(partnerDocument.RootElement, "partner", "partnerWidget");
    }

    /// <summary>Two distinct operations cannot publish the same ID under separate document names.</summary>
    [Fact]
    public async Task ShouldRejectBothDocumentsGivenCrossDocumentOperationIdCollision()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateNamedApp();
        _ = app.MapPortiaGet<HttpGetWidget, string>("/public-widgets/{widget_id}").WithGroupName("public");
        _ = app.MapGet("/partner-widgets", () => Results.Ok()).WithName("httpGetWidget").WithGroupName("partner");
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        var publicFailure = await Record.ExceptionAsync(() => client.GetAsync("/openapi/public.json", ct));
        var partnerFailure = await Record.ExceptionAsync(() => client.GetAsync("/openapi/partner.json", ct));

        // Assert
        foreach (var failure in new[] { publicFailure, partnerFailure })
        {
            var message = Assert.IsType<InvalidOperationException>(failure).Message;
            Assert.Contains("operationId 'httpGetWidget' is duplicated across documents", message, StringComparison.Ordinal);
            Assert.Contains("public", message, StringComparison.Ordinal);
            Assert.Contains("partner", message, StringComparison.Ordinal);
        }
    }

    /// <summary>An invalid local document leaves another document available.</summary>
    [Fact]
    public async Task ShouldServeOtherDocumentGivenLocalOperationIdCollision()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var app = CreateNamedApp();
        _ = app.MapPortiaGet<HttpGetWidget, string>("/public-widgets/{widget_id}").WithGroupName("public");
        _ = app.MapGet("/public-alias", () => Results.Ok()).WithName("httpGetWidget").WithGroupName("public");
        _ = app.MapGet("/partner-health", () => Results.Ok()).WithGroupName("partner");
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var healthy = await client.GetAsync("/openapi/partner.json", ct);
        var failure = await Record.ExceptionAsync(() => client.GetAsync("/openapi/public.json", ct));

        // Assert
        Assert.Equal(System.Net.HttpStatusCode.OK, healthy.StatusCode);
        Assert.Contains("operationId 'httpGetWidget' is duplicated", Assert.IsType<InvalidOperationException>(failure).Message,
            StringComparison.Ordinal);
    }

    /// <summary>Pre-start export and HTTP serve identical YAML for the selected document.</summary>
    [Fact]
    public async Task ShouldExportSelectedDocumentGivenUnstartedHost()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"portia-openapi-{Guid.NewGuid():N}.yml");
        await using var app = CreateNamedApp();
        _ = app.MapGet("/public-health", () => Results.Ok()).WithGroupName("public");
        _ = app.MapGet("/partner-health", () => Results.Ok()).WithGroupName("partner");

        try
        {
            // Act
            await app.WritePortiaOpenApiYamlAsync("public", path, ct);
            await app.StartAsync(ct);
            using var client = app.GetTestClient();
            var served = await client.GetByteArrayAsync("/openapi/public.yaml", ct);

            // Assert
            Assert.Equal(await File.ReadAllBytesAsync(path, ct), served);
            var yaml = Encoding.UTF8.GetString(served);
            Assert.Contains("/public-health:", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("/partner-health:", yaml, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    static void AssertWidgetDocument(JsonElement document, string name, string operationId)
    {
        Assert.Equal(name, document.GetProperty("info").GetProperty("version").GetString());
        var paths = document.GetProperty("paths");
        Assert.Equal(2, paths.EnumerateObject().Count());
        Assert.True(paths.TryGetProperty("/health", out _));
        var operation = paths.GetProperty($"/{name}-widgets/{{widget_id}}").GetProperty("get");
        Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
        Assert.Equal(["widget_id", "include_archived"], operation.GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString()));
        Assert.True(operation.GetProperty("responses").TryGetProperty("200", out _));
        Assert.True(document.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("token", out _));
    }

    static void MapPartnerWidget(WebApplication app) =>
        _ = app.MapPortiaGet<HttpGetWidget, string>("/partner-widgets/{widget_id}")
            .WithName("partnerWidget").WithGroupName("partner");

    static WebApplication CreateNamedApp()
    {
        var builder = CreateBuilder();
        _ = builder.Services.AddHttpTests();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _ = builder.Services.AddPortia().AddHttp(options =>
        {
            _ = options.OpenApi.AddDocument("public").AddDocument("partner");
            ConfigurePortia(options);
        });
        var app = builder.Build();
        _ = app.MapPortiaOpenApi();
        return app;
    }

    static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        _ = builder.WebHost.UseTestServer();
        return builder;
    }

    static void ConfigurePortia(PortiaHttpOptions options) =>
        options.OpenApi.SecuritySchemes.Add("token", new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer" });
}
