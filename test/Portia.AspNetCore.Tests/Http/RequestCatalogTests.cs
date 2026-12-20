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
    /// <summary>Reusing a resolver cannot silently replace the permissions already selected for a request.</summary>
    [Fact]
    public void ShouldRejectDifferentPermissionPolicyGivenSameResolverAndRequest()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia()
            .AddScopedPermissionPolicy<CatalogChangeStatus, CatalogStatusScopeResolver>(CatalogStatusScopeResolver.Permissions);
        var before = services.ToArray();
        var conflicting = new RequestPermissionPolicy<CatalogChangeStatus>(new RequestPermissionCheck("records:edit", "account"));

        // Act
        var error = Record.Exception(() =>
        {
            _ = builder.AddScopedPermissionPolicy<CatalogChangeStatus, CatalogStatusScopeResolver>(conflicting);
        });

        // Assert
        Assert.Contains("conflicting authorization declarations", Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(before, services.ToArray());
    }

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
            .AddRequestHandler<CatalogDynamicHandler>()
            .AddRequestActorPolicy<CatalogRead>(RequestActorPolicy.Authenticated)
            .AddRequestActorPolicy<CatalogDynamic>(RequestActorPolicy.Authenticated);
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
            .AddRequestHandler<CatalogPublicPutHandler>()
            .AddRequestActorPolicy<CatalogPublicPut>(RequestActorPolicy.Public).AddRequestHandler<CatalogInternalPutHandler>()
            .AddRequestActorPolicy<CatalogInternalPut>(RequestActorPolicy.System)
            .AddScopedPermissionPolicy<CatalogPublicPut, CatalogPutScopeResolver>(CatalogPutScopeResolver.PublicPermissions)
            .AddScopedPermissionPolicy<CatalogInternalPut, CatalogPutScopeResolver>(CatalogPutScopeResolver.InternalPermissions);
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
            .AddRequestHandler<CatalogChangeStatusHandler>()
            .AddRequestActorPolicy<CatalogChangeStatus>(RequestActorPolicy.Public).AddScopedPermissionPolicy<CatalogChangeStatus, CatalogStatusScopeResolver>(CatalogStatusScopeResolver.Permissions);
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
        using var mismatched = await client.PostAsJsonAsync("/status", new CatalogChangeStatus("mismatch"), ct);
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
        Assert.Equal(HttpStatusCode.Forbidden, mismatched.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(["system", "account", "account", "account"], trace.ResolvedScopes);
        Assert.Equal(DeclaredPermissions("archived").Select(permission => (permission.Name, new RequestPermissionScope("system", "workspace")))
            .Concat(DeclaredPermissions("published").Select(permission => (permission.Name, new RequestPermissionScope("account", "account-1")))),
            trace.Checks);
        Assert.Equal(DeclaredPermissions("published"),
            CatalogStatusScopeResolver.Permissions.Select(new CatalogChangeStatus("published")));
        Assert.Null(CatalogStatusScopeResolver.Permissions.Select(new CatalogChangeStatus("other")));

        JsonElement AuthorizationAt(string path) =>
            paths.GetProperty(path).GetProperty("post").GetProperty("x-authorization");

        RequestPermissionCheck[] DeclaredPermissions(string value) => cases.GetProperty(value).EnumerateArray()
            .Select(permission => new RequestPermissionCheck(permission.GetProperty("name").GetString()!,
                permission.GetProperty("scope").GetString()!)).ToArray();

        static void MapStatus(IEndpointRouteBuilder routes, string name) =>
            routes.MapPortiaPost<CatalogChangeStatus>("/status").WithName(name);
    }

    /// <summary>Documentation and policy selection describe the stored scope without reading a card.</summary>
    [Fact]
    public async Task ShouldPublishRecordScopesGivenStaticDeclarations()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var request = new CatalogEditCard("card-1");
        var trace = new CatalogCardTrace(null, grantEdit: true);
        await using var app = CreateCardApp(trace);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", ct));
        var catalog = app.CreatePortiaRequestCatalog();
        var selected = CatalogCardScopeResolver.Permissions.Select(request);

        // Assert
        var authorization = doc.RootElement.GetProperty("paths").GetProperty("/cards/edit")
            .GetProperty("post").GetProperty("x-authorization");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(authorization.GetRawText()),
            Entry(catalog, typeof(CatalogEditCard))["authorization"]));
        var published = authorization.GetProperty("authorizerPermissions")[0].GetProperty("permissions");
        Assert.NotNull(selected);
        Assert.Equal("workspace", published[0].GetProperty("scope").GetString());
        Assert.Equal(RequestPermissionCheck.ForRecord("cards:edit", "tenant", "site", "system"), selected[1]);
        Assert.Equal(selected[1].Name, published[1].GetProperty("name").GetString());
        Assert.True(published[1].GetProperty("scopeFromRecord").GetBoolean());
        Assert.False(published[1].TryGetProperty("scope", out _));
        Assert.Equal(["site", "system", "tenant"], selected[1].AllowedScopeKinds);
        Assert.Equal(selected[1].AllowedScopeKinds,
            published[1].GetProperty("allowedScopeKinds").EnumerateArray().Select(kind => kind.GetString()!));
        Assert.Equal(0, trace.AuthorizersCreated);
        Assert.Empty(trace.Lookups);
        Assert.Empty(trace.Checks);
    }

    /// <summary>Portia checks the stored scope and requires each applicable grant before editing a card.</summary>
    [Theory]
    [InlineData("tenant", true, HttpStatusCode.NoContent, 4)]
    [InlineData("site", true, HttpStatusCode.NoContent, 4)]
    [InlineData("system", true, HttpStatusCode.Forbidden, 2)]
    [InlineData("Tenant", true, HttpStatusCode.Forbidden, 2)]
    [InlineData("site", false, HttpStatusCode.Forbidden, 3)]
    [InlineData(null, true, HttpStatusCode.NotFound, 2)]
    public async Task ShouldEnforcePermissionsGivenStoredCardScope(
        string? storedKind,
        bool grantEdit,
        HttpStatusCode expectedStatus,
        int expectedCheckCount
    )
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        RequestPermissionScope? storedScope = storedKind is null ? null : new(storedKind, "owner-1");
        var trace = new CatalogCardTrace(storedScope, grantEdit);
        await using var app = CreateCardApp(trace);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var response = await client.PostAsJsonAsync("/cards/edit", new { card_id = "card-1" }, ct);

        // Assert
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal(["card-1"], trace.Lookups);
        (string Permission, RequestPermissionScope Scope)[] checks =
        [
            ("workspace:access", new("workspace", "workspace-1")),
            ("workspace:membership", new("workspace", "workspace-1")),
            ("cards:edit", storedScope.GetValueOrDefault()),
            ("cards:manage", storedScope.GetValueOrDefault())
        ];
        Assert.Equal(checks.Take(expectedCheckCount), trace.Checks);
        Assert.Equal(2, trace.ChecksAtLookup);
        Assert.Equal(expectedStatus == HttpStatusCode.NoContent ? 1 : 0, trace.Edits);
    }

    /// <summary>Even a fixed check declared after a record check can deny access before the lookup.</summary>
    [Theory]
    [InlineData("workspace:access", 1)]
    [InlineData("workspace:membership", 2)]
    public async Task ShouldSkipRecordLookupGivenDeniedFixedScope(string deniedPermission, int expectedCheckCount)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var trace = new CatalogCardTrace(null, grantEdit: true) { DeniedFixedPermission = deniedPermission };
        await using var app = CreateCardApp(trace);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var response = await client.PostAsJsonAsync("/cards/edit", new { card_id = "card-1" }, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(expectedCheckCount, trace.Checks.Count);
        Assert.Equal(deniedPermission, trace.Checks[^1].Permission);
        Assert.Empty(trace.Lookups);
        Assert.Equal(0, trace.Edits);
    }

    /// <summary>The record scope declaration owns an immutable snapshot of valid kinds.</summary>
    [Fact]
    public void ShouldSnapshotRecordScopeKindsGivenMutableInput()
    {
        // Arrange
        string[] kinds = ["tenant", "site"];

        // Act
        var permission = RequestPermissionCheck.ForRecord("cards:edit", kinds);
        kinds[0] = "system";

        // Assert
        Assert.Null(permission.Scope);
        Assert.Equal(["site", "tenant"], permission.AllowedScopeKinds);
    }

    /// <summary>Record scope checks require a nonempty set of distinct, nonblank kinds.</summary>
    [Theory]
    [MemberData(nameof(InvalidRecordScopeKinds))]
    public void ShouldRejectRecordScopeKindsGivenInvalidSet(string[] kinds)
    {
        // Arrange
        const string name = "cards:edit";

        // Act
        var error = Record.Exception(() => RequestPermissionCheck.ForRecord(name, kinds));

        // Assert
        Assert.Equal("allowedScopeKinds", Assert.IsType<ArgumentException>(error).ParamName);
    }

    /// <summary>Invalid sets of known scope kinds.</summary>
    public static TheoryData<string[]> InvalidRecordScopeKinds =>
        [new([]), new(["tenant", " "]), new(["tenant", "tenant"])];

    static WebApplication CreateCardApp(CatalogCardTrace trace)
    {
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddSingleton(trace);
        _ = builder.Services.AddSingleton<IScopedPermissionEvaluator, CatalogCardEvaluator>();
        _ = builder.Services.AddPortia().AddHttp(options => options.OpenApi.IncludeRequestAuthorization = true)
            .AddRequestHandler<CatalogEditCardHandler>()
            .AddRequestActorPolicy<CatalogEditCard>(RequestActorPolicy.Public).AddScopedPermissionPolicy<CatalogEditCard, CatalogCardScopeResolver>(CatalogCardScopeResolver.Permissions);
        var app = builder.Build();
        _ = app.MapPortiaPost<CatalogEditCard>("/cards/edit");
        _ = app.MapPortiaOpenApi();
        return app;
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
            .AddRequestHandler<CatalogChangeStatusHandler>()
            .AddRequestActorPolicy<CatalogChangeStatus>(RequestActorPolicy.Public).AddScopedPermissionPolicy<CatalogChangeStatus, CatalogStatusScopeResolver>(CatalogStatusScopeResolver.Permissions);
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
[RequestTransport("callable")]
sealed record CatalogRead : IRequest, IReadOnlyRequest, ICatalogRequest;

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
[RequestTransport("callable")]
sealed record CatalogDynamic(int Id) : IRequest;

sealed class CatalogDynamicHandler : IRequestHandler<CatalogDynamic>
{
    public ValueTask<Result> HandleAsync(IRequestContext<CatalogDynamic> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

sealed record CatalogPublicPut(string Mode) : IRequest;
sealed record CatalogInternalPut(string Mode) : IRequest;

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

sealed class CatalogPutScopeResolver :
    IRequestPermissionScopeResolver<CatalogPublicPut>,
    IRequestPermissionScopeResolver<CatalogInternalPut>
{
    internal static RequestPermissionPolicy<CatalogPublicPut> PublicPermissions { get; } =
        new(new RequestPermissionCheck("records:publish", "account"));

    internal static RequestPermissionPolicy<CatalogInternalPut> InternalPermissions { get; } =
        new(new RequestPermissionCheck("records:review", "system"));

    public ValueTask<Result<RequestPermissionScope>> ResolveScopeAsync(
        IRequestContext<CatalogPublicPut> context,
        string? scopeKind,
        CancellationToken ct
    ) => throw new InvalidOperationException("Metadata must not execute authorizers.");

    public ValueTask<Result<RequestPermissionScope>> ResolveScopeAsync(
        IRequestContext<CatalogInternalPut> context,
        string? scopeKind,
        CancellationToken ct
    ) => throw new InvalidOperationException("Metadata must not execute authorizers.");
}

sealed record CatalogChangeStatus(string Status) : IRequest;

sealed class CatalogChangeStatusHandler : IRequestHandler<CatalogChangeStatus>
{
    public ValueTask<Result> HandleAsync(IRequestContext<CatalogChangeStatus> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

sealed class CatalogStatusScopeResolver(CatalogScopeTrace trace) : IRequestPermissionScopeResolver<CatalogChangeStatus>
{
    public static RequestPermissionPolicy<CatalogChangeStatus> Permissions { get; } =
        new("status", request => request.Status,
            new Dictionary<string, RequestPermissionCheck[]>
            {
                ["archived"] = [new("records:read", "system"), new("records:archive", "system")],
                ["published"] = [new("records:publish", "account")],
                ["missing"] = [new("records:publish", "account")],
                ["mismatch"] = [new("records:publish", "account")]
            });

    public ValueTask<Result<RequestPermissionScope>> ResolveScopeAsync(
        IRequestContext<CatalogChangeStatus> context,
        string? scopeKind,
        CancellationToken ct
    )
    {
        var kind = scopeKind ?? throw new InvalidOperationException("Expected a fixed scope kind.");
        trace.ResolvedScopes.Add(kind);

        if (context.Request.Status == "missing")
            return ValueTask.FromResult<Result<RequestPermissionScope>>(RequestError.NotFound("The account does not exist."));

        if (context.Request.Status == "mismatch")
            return ValueTask.FromResult<Result<RequestPermissionScope>>(new RequestPermissionScope("system", "workspace"));

        return ValueTask.FromResult<Result<RequestPermissionScope>>(new RequestPermissionScope(kind,
            kind == "system" ? "workspace" : "account-1"));
    }
}

sealed class CatalogScopeTrace
{
    internal List<string> ResolvedScopes { get; } = [];
    internal List<(string Permission, RequestPermissionScope Scope)> Checks { get; } = [];
}

sealed class CatalogScopedPermissionEvaluator(CatalogScopeTrace trace) : IScopedPermissionEvaluator
{
    public ValueTask<Result> EvaluateAsync(
        ClaimsPrincipal actor,
        string permission,
        RequestPermissionScope scope,
        CancellationToken ct
    )
    {
        trace.Checks.Add((permission, scope));
        return ValueTask.FromResult(permission == "records:archive" && scope.Kind == "system"
            ? Result.Failure(RequestError.Forbidden("Archiving is blocked."))
            : Result.Success);
    }
}

sealed record CatalogEditCard(string CardId) : IRequest;

sealed class CatalogEditCardHandler(CatalogCardTrace trace) : IRequestHandler<CatalogEditCard>
{
    public ValueTask<Result> HandleAsync(IRequestContext<CatalogEditCard> context, CancellationToken ct)
    {
        trace.Edits++;
        return ValueTask.FromResult(Result.Success);
    }
}

sealed class CatalogCardTrace(RequestPermissionScope? scope, bool grantEdit)
{
    internal int AuthorizersCreated { get; set; }
    internal int Edits { get; set; }
    internal int ChecksAtLookup { get; private set; }
    internal bool GrantEdit { get; } = grantEdit;
    internal string? DeniedFixedPermission { get; init; }
    internal List<string> Lookups { get; } = [];
    internal List<(string Permission, RequestPermissionScope Scope)> Checks { get; } = [];

    internal Result<RequestPermissionScope> ReadCardScope(string cardId)
    {
        ChecksAtLookup = Checks.Count;
        Lookups.Add(cardId);
        return cardId == "card-1" && scope is { } stored
            ? stored
            : RequestError.NotFound("Card not found.");
    }
}

sealed class CatalogCardScopeResolver : IRequestPermissionScopeResolver<CatalogEditCard>
{
    readonly CatalogCardTrace _trace;

    public CatalogCardScopeResolver(CatalogCardTrace trace)
    {
        trace.AuthorizersCreated++;
        _trace = trace;
    }

    public static RequestPermissionPolicy<CatalogEditCard> Permissions { get; } =
        new(new RequestPermissionCheck("workspace:access", "workspace"),
            RequestPermissionCheck.ForRecord("cards:edit", "system", "tenant", "site"),
            new RequestPermissionCheck("workspace:membership", "workspace"),
            RequestPermissionCheck.ForRecord("cards:manage", "tenant", "site"));

    public ValueTask<Result<RequestPermissionScope>> ResolveScopeAsync(
        IRequestContext<CatalogEditCard> context,
        string? scopeKind,
        CancellationToken ct
    ) => ValueTask.FromResult<Result<RequestPermissionScope>>(scopeKind is null
        ? _trace.ReadCardScope(context.Request.CardId)
        : new RequestPermissionScope(scopeKind, "workspace-1"));
}

sealed class CatalogCardEvaluator(CatalogCardTrace trace) : IScopedPermissionEvaluator
{
    public ValueTask<Result> EvaluateAsync(
        ClaimsPrincipal actor,
        string permission,
        RequestPermissionScope scope,
        CancellationToken ct
    )
    {
        trace.Checks.Add((permission, scope));
        return ValueTask.FromResult(permission == trace.DeniedFixedPermission || permission == "cards:edit" && !trace.GrantEdit
            ? Result.Failure(RequestError.Forbidden("Editing is blocked."))
            : Result.Success);
    }
}
