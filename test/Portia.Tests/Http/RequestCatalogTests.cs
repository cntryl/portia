using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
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
        var yaml = await client.GetStringAsync("/openapi/v1.yml", ct);

        // Assert
        var paths = doc.RootElement.GetProperty("paths");
        var operation = paths.GetProperty("/records").GetProperty("get");
        Assert.Equal(include, operation.TryGetProperty("x-authorization", out var rule));
        Assert.Equal(include, yaml.Contains("x-authorization:", StringComparison.Ordinal));

        if (!include)
            return;


        Assert.Equal("authenticated", rule.GetProperty("actor").GetString());
        Assert.True(rule.GetProperty("standardActorPolicy").GetBoolean());
        Assert.Equal("records:read", rule.GetProperty("permission").GetString());
        Assert.False(rule.GetProperty("dynamicPermission").GetBoolean());
        Assert.True(rule.GetProperty("hasAuthorizer").GetBoolean());
        var dynamicRule = paths.GetProperty("/records/dynamic").GetProperty("post").GetProperty("x-authorization");
        Assert.Equal(JsonValueKind.Null, dynamicRule.GetProperty("permission").ValueKind);
        Assert.True(dynamicRule.GetProperty("dynamicPermission").GetBoolean());
    }

    /// <summary>One typed PUT route describes each request case with its own actor declaration.</summary>
    [Fact]
    public async Task ShouldDescribeEachRequestGivenBodySelectedPut()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddSingleton<IScopedPermissionEvaluator, CatalogScopedPermissionEvaluator>();
        _ = builder.Services.AddSingleton(new CatalogScopeTrace());
        _ = builder.Services.AddPortia().AddHttp(options => options.OpenApi.IncludeRequestAuthorization = true)
            .AddRequestHandler<CatalogPublicPutHandler>().AddRequestHandler<CatalogInternalPutHandler>()
            .AddRequestAuthorizer<CatalogPutAuthorizer>();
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
        var publicRule = Rule("public");
        Assert.Equal("public", publicRule.GetProperty("actor").GetString());
        Assert.Equal("records:publish",
            publicRule.GetProperty("authorizerPermissions")[0].GetProperty("permissions")[0].GetProperty("name").GetString());
        var internalRule = Rule("internal");
        Assert.Equal("system", internalRule.GetProperty("actor").GetString());
        Assert.Equal("records:review",
            internalRule.GetProperty("authorizerPermissions")[0].GetProperty("permissions")[0].GetProperty("name").GetString());

        var route = Assert.Single(Entry(catalog, typeof(CatalogInternalPut))["http"]!.AsArray());
        Assert.Equal("/choices", route!["path"]!.GetValue<string>());
        Assert.Equal("PUT", route["method"]!.GetValue<string>());
        Assert.Equal("mode", route["selector"]!.GetValue<string>());
        Assert.Equal("internal", route["case"]!.GetValue<string>());

        JsonElement Rule(string choice)
        {
            var reference = mapping.GetProperty(choice).GetString()!;
            return components.GetProperty(reference[(reference.LastIndexOf('/') + 1)..])
                .GetProperty("x-authorization");
        }
    }

    /// <summary>Published checks are the same scoped permissions passed to the authorizer.</summary>
    [Fact]
    public async Task ShouldDescribeAndEnforceSamePermissionsGivenRequestVariants()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        var trace = new CatalogScopeTrace();
        _ = builder.Services.AddSingleton(trace);
        _ = builder.Services.AddSingleton<IScopedPermissionEvaluator, CatalogScopedPermissionEvaluator>();
        _ = builder.Services.AddPortia().AddHttp(options => options.OpenApi.IncludeRequestAuthorization = true)
            .AddRequestHandler<CatalogChangeStatusHandler>().AddRequestAuthorizer<CatalogStatusAuthorizer>();
        await using var app = builder.Build();
        MapStatus(app, "SetCatalogStatus");
        MapStatus(app.MapGroup("/other"), "SetOtherCatalogStatus");
        _ = app.MapPortiaOpenApi();
        var catalog = app.CreatePortiaRequestCatalog();
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", ct));
        var checksDuringExport = trace.Checks.Count;
        using var archived = await client.PostAsJsonAsync("/status", new CatalogChangeStatus("archived"), ct);
        using var published = await client.PostAsJsonAsync("/other/status", new CatalogChangeStatus("published"), ct);
        using var missing = await client.PostAsJsonAsync("/status", new CatalogChangeStatus("missing"), ct);
        using var unknown = await client.PostAsJsonAsync("/status", new CatalogChangeStatus("other"), ct);

        // Assert
        Assert.Equal(0, checksDuringExport);
        var paths = doc.RootElement.GetProperty("paths");
        var status = AuthorizationAt("/status");
        Assert.Equal(status.GetRawText(), AuthorizationAt("/other/status").GetRawText());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(status.GetRawText()),
            Entry(catalog, typeof(CatalogChangeStatus))["authorization"]));
        var policy = Assert.Single(status.GetProperty("authorizerPermissions").EnumerateArray());
        Assert.Equal("status", policy.GetProperty("selector").GetString());
        var cases = policy.GetProperty("cases");
        Assert.Equal(HttpStatusCode.Forbidden, archived.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, published.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(["system", "account", "account"], trace.ResolvedScopes);
        Assert.Equal(DeclaredPermissions("archived").Select(permission => (permission, "workspace"))
            .Concat(DeclaredPermissions("published").Select(permission => (permission, "account-1"))), trace.Checks);
        Assert.Equal(DeclaredPermissions("published"),
            CatalogStatusAuthorizer.Permissions.Select(new CatalogChangeStatus("published")));
        Assert.Null(CatalogStatusAuthorizer.Permissions.Select(new CatalogChangeStatus("other")));

        JsonElement AuthorizationAt(string path) =>
            paths.GetProperty(path).GetProperty("post").GetProperty("x-authorization");

        RequestPermissionCheck[] DeclaredPermissions(string value) => cases.GetProperty(value).EnumerateArray()
            .Select(permission => new RequestPermissionCheck(permission.GetProperty("name").GetString()!,
                permission.GetProperty("scope").GetString()!)).ToArray();

        static void MapStatus(IEndpointRouteBuilder routes, string name) =>
            routes.MapPortiaPost<CatalogChangeStatus>("/status").WithName(name);
    }

    static JsonNode Entry(JsonObject catalog, Type type) => catalog["requests"]!.AsArray()
        .Single(request => request!["type"]!.GetValue<string>() == type.ToString())!;

    /// <summary>Hosted permission policies require a runtime evaluator before requests can be accepted.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenPermissionPolicyWithoutScopedEvaluator()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddSingleton(new CatalogScopeTrace());
        _ = builder.Services.AddPortia()
            .AddRequestHandler<CatalogChangeStatusHandler>().AddRequestAuthorizer<CatalogStatusAuthorizer>();
        await using var app = builder.Build();

        // Act
        var error = await Record.ExceptionAsync(() => app.StartAsync(ct));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("IScopedPermissionEvaluator", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(CatalogChangeStatus), failure.Message, StringComparison.Ordinal);
    }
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

sealed class CatalogPutAuthorizer :
    IRequestPermissionAuthorizer<CatalogPublicPut>,
    IRequestPermissionAuthorizer<CatalogInternalPut>
{
    static RequestPermissionPolicy<CatalogPublicPut> IRequestPermissionAuthorizer<CatalogPublicPut>.Permissions { get; } =
        new(new RequestPermissionCheck("records:publish", "account"));

    static RequestPermissionPolicy<CatalogInternalPut> IRequestPermissionAuthorizer<CatalogInternalPut>.Permissions { get; } =
        new(new RequestPermissionCheck("records:review", "system"));

    public ValueTask<Result<string>> ResolveScopeAsync(
        IRequestContext<CatalogPublicPut> context,
        string scope,
        CancellationToken ct
    ) => throw new InvalidOperationException("Metadata must not execute authorizers.");

    public ValueTask<Result<string>> ResolveScopeAsync(
        IRequestContext<CatalogInternalPut> context,
        string scope,
        CancellationToken ct
    ) => throw new InvalidOperationException("Metadata must not execute authorizers.");
}

sealed record CatalogChangeStatus(string Status) : IRequest, IPublicRequest;

sealed class CatalogChangeStatusHandler : IRequestHandler<CatalogChangeStatus>
{
    public ValueTask<Result> HandleAsync(IRequestContext<CatalogChangeStatus> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

sealed class CatalogStatusAuthorizer(CatalogScopeTrace trace) : IRequestPermissionAuthorizer<CatalogChangeStatus>
{
    public static RequestPermissionPolicy<CatalogChangeStatus> Permissions { get; } =
        new("status", request => request.Status,
            new Dictionary<string, RequestPermissionCheck[]>
            {
                ["archived"] = [new("records:read", "system"), new("records:archive", "system")],
                ["published"] = [new("records:publish", "account")],
                ["missing"] = [new("records:publish", "account")]
            });

    public ValueTask<Result<string>> ResolveScopeAsync(
        IRequestContext<CatalogChangeStatus> context,
        string scope,
        CancellationToken ct
    )
    {
        trace.ResolvedScopes.Add(scope);

        if (context.Request.Status == "missing")
            return ValueTask.FromResult<Result<string>>(RequestError.NotFound("The account does not exist."));

        return ValueTask.FromResult<Result<string>>(scope == "system" ? "workspace" : "account-1");
    }
}

sealed class CatalogScopeTrace
{
    internal List<string> ResolvedScopes { get; } = [];
    internal List<(RequestPermissionCheck Permission, string ScopeId)> Checks { get; } = [];
}

sealed class CatalogScopedPermissionEvaluator(CatalogScopeTrace trace) : IScopedPermissionEvaluator
{
    public ValueTask<Result> EvaluateAsync(
        ClaimsPrincipal actor,
        RequestPermissionCheck permission,
        string scopeId,
        CancellationToken ct
    )
    {
        trace.Checks.Add((permission, scopeId));
        return ValueTask.FromResult(permission is { Name: "records:archive", Scope: "system" }
            ? Result.Failure(RequestError.Forbidden("Archiving is blocked."))
            : Result.Success);
    }
}
