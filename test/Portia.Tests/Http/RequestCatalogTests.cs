using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace Cntryl.Portia;

/// <summary>Checks inventory and authorization metadata for selected host registrations.</summary>
public sealed class RequestCatalogTests
{
    /// <summary>The inventory uses final routes and distinguishes local and send-only contracts.</summary>
    [Fact]
    public async Task ShouldDescribeSelectedRequestsGivenApiAndWorkerCompositions()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.Services.AddPortia().AddHttp().AddRequestHandler<CatalogReadHandler>()
            .AddRequestHandler<CatalogLocalHandler>();
        await using var app = builder.Build();
        var group = app.MapGroup("/v1");
        _ = group.MapPortiaGet<CatalogRead>("/records").ExcludeFromDescription();
        _ = group.MapPortiaGet<CatalogRead>("/other-records").ExcludeFromDescription();

        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<CatalogLocalHandler>().RegisterDynamicRequest<CatalogRead>();
        using var worker = services.BuildServiceProvider();
        var reverse = new ServiceCollection();
        _ = reverse.AddPortia().RegisterDynamicRequest<CatalogRead>().AddRequestHandler<CatalogLocalHandler>();
        using var reverseWorker = reverse.BuildServiceProvider();

        // Act
        var apiCatalog = app.CreatePortiaRequestCatalog();
        var workerCatalog = worker.CreatePortiaRequestCatalog();

        // Assert
        Assert.Equal(1, apiCatalog["formatVersion"]!.GetValue<int>());
        var apiRead = Entry(apiCatalog, typeof(CatalogRead));
        Assert.Equal("test.catalog.read", apiRead["discriminator"]!.GetValue<string>());
        Assert.Equal(2, apiRead["schemaVersion"]!.GetValue<int>());
        Assert.True(apiRead["callable"]!.GetValue<bool>());
        Assert.True(apiRead["handled"]!.GetValue<bool>());
        Assert.True(apiRead["readOnly"]!.GetValue<bool>());
        Assert.Equal(["/v1/other-records", "/v1/records"],
            apiRead["http"]!.AsArray().Select(route => route!["path"]!.GetValue<string>()));
        Assert.All(apiRead["http"]!.AsArray(), route => Assert.Equal("GET", route!["method"]!.GetValue<string>()));
        var workerRead = Entry(workerCatalog, typeof(CatalogRead));
        Assert.False(workerRead["handled"]!.GetValue<bool>());
        Assert.Empty(workerRead["http"]!.AsArray());
        var local = Entry(workerCatalog, typeof(CatalogLocal));
        Assert.True(local["handled"]!.GetValue<bool>());
        Assert.False(local["callable"]!.GetValue<bool>());
        Assert.Null(local["discriminator"]);
        Assert.Equal(workerCatalog.ToJsonString(), reverseWorker.CreatePortiaRequestCatalog().ToJsonString());
    }

    /// <summary>OpenAPI uses the actual request registry when the host opts in.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldPublishDeclaredAuthorizationGivenOptedInDocument(bool include)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _ = builder.Services.AddPortia().RequireRequestActors()
            .AddHttp(options => options.OpenApi.IncludeRequestAuthorization = include)
            .AddRequestAuthorizer<CatalogFamilyAuthorizer>().AddRequestHandler<CatalogReadHandler>()
            .AddRequestHandler<CatalogDynamicHandler>();
        await using var app = builder.Build();
        _ = app.MapPortiaGet<CatalogRead>("/records");
        _ = app.MapPortiaPost<CatalogDynamic>("/records/dynamic");
        _ = app.MapPortiaOpenApi();
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", ct));

        // Assert
        var paths = doc.RootElement.GetProperty("paths");
        var operation = paths.GetProperty("/records").GetProperty("get");
        Assert.Equal(include, operation.TryGetProperty("x-portia-authorization", out var rule));

        if (!include)
            return;


        Assert.Equal("authenticated", rule.GetProperty("actor").GetString());
        Assert.True(rule.GetProperty("standardActorPolicy").GetBoolean());
        Assert.Equal("records:read", rule.GetProperty("permission").GetString());
        Assert.False(rule.GetProperty("dynamicPermission").GetBoolean());
        Assert.True(rule.GetProperty("hasAuthorizer").GetBoolean());
        var dynamicRule = paths.GetProperty("/records/dynamic").GetProperty("post").GetProperty("x-portia-authorization");
        Assert.Equal(JsonValueKind.Null, dynamicRule.GetProperty("permission").ValueKind);
        Assert.True(dynamicRule.GetProperty("dynamicPermission").GetBoolean());
        Assert.Contains("x-portia-authorization:", await client.GetStringAsync("/openapi/v1.yml", ct),
            StringComparison.Ordinal);
    }

    /// <summary>One typed PUT route describes each request case with its own actor declaration.</summary>
    [Fact]
    public async Task ShouldDescribeEachRequestGivenBodySelectedPut()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia().AddHttp(options => options.OpenApi.IncludeRequestAuthorization = true)
            .AddRequestHandler<CatalogPublicPutHandler>().AddRequestHandler<CatalogInternalPutHandler>();
        await using var app = builder.Build();
        _ = app.MapPortiaPutByBody("/choices", "selectCatalogCase", "mode")
            .Case<CatalogPublicPut>("public").Case<CatalogInternalPut>("internal");
        _ = app.MapPortiaOpenApi();
        var catalog = app.CreatePortiaRequestCatalog();
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", ct));

        // Assert
        var components = doc.RootElement.GetProperty("components").GetProperty("schemas");
        var schema = doc.RootElement.GetProperty("paths").GetProperty("/choices").GetProperty("put")
            .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        var mapping = schema.GetProperty("discriminator").GetProperty("mapping");
        Assert.Equal("public", Actor("public"));
        Assert.Equal("system", Actor("internal"));

        var route = Assert.Single(Entry(catalog, typeof(CatalogInternalPut))["http"]!.AsArray());
        Assert.Equal("/choices", route!["path"]!.GetValue<string>());
        Assert.Equal("PUT", route["method"]!.GetValue<string>());
        Assert.Equal("mode", route["selector"]!.GetValue<string>());
        Assert.Equal("internal", route["case"]!.GetValue<string>());

        string? Actor(string choice)
        {
            var reference = mapping.GetProperty(choice).GetString()!;
            return components.GetProperty(reference[(reference.LastIndexOf('/') + 1)..])
                .GetProperty("x-portia-authorization").GetProperty("actor").GetString();
        }
    }

    static JsonNode Entry(JsonObject catalog, Type type) => catalog["requests"]!.AsArray()
        .Single(request => request!["type"]!.GetValue<string>() == type.ToString())!;
}

interface ICatalogRequest : IRequestBase;

[RequestRoute("*", "catalog-tests", "records", "read")]
[Discriminator("test.catalog.read", 2)]
[RequiresPermission("records:read")]
sealed record CatalogRead : IRequest, ICallable, IReadOnlyRequest, IAuthenticatedRequest, ICatalogRequest;

sealed class CatalogReadHandler : IRequestHandler<CatalogRead>
{
    public ValueTask<Result> HandleAsync(IRequestContext<CatalogRead> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

sealed class CatalogFamilyAuthorizer : IRequestAuthorizer<ICatalogRequest>
{
    public CatalogFamilyAuthorizer() => throw new InvalidOperationException("Metadata must not execute authorizers.");

    public ValueTask<Result> AuthorizeAsync(IRequestContext<ICatalogRequest> context, CancellationToken ct) =>
        throw new InvalidOperationException("Metadata must not execute authorizers.");
}

sealed record CatalogLocal : IRequest;

sealed class CatalogLocalHandler : IRequestHandler<CatalogLocal>
{
    public ValueTask<Result> HandleAsync(IRequestContext<CatalogLocal> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

[RequestRoute("*", "catalog-tests", "records", "dynamic")]
[Discriminator("test.catalog.dynamic", 1)]
[RequiresPermission("records:{Id}")]
sealed record CatalogDynamic(int Id) : IRequest, ICallable, IAuthenticatedRequest;

sealed class CatalogDynamicHandler : IRequestHandler<CatalogDynamic>
{
    public ValueTask<Result> HandleAsync(IRequestContext<CatalogDynamic> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

sealed record CatalogPublicPut(string Mode) : IRequest, IPublicRequest;
sealed record CatalogInternalPut(string Mode) : IRequest, ISystemRequest;

sealed class CatalogPublicPutHandler : IRequestHandler<CatalogPublicPut>
{
    public ValueTask<Result> HandleAsync(IRequestContext<CatalogPublicPut> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

sealed class CatalogInternalPutHandler : IRequestHandler<CatalogInternalPut>
{
    public ValueTask<Result> HandleAsync(IRequestContext<CatalogInternalPut> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}
