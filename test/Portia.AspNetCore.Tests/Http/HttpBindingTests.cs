using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Exercises <c>RequestHttpBindingGenerator</c>'s generated interceptors end to end through a
///     real ASP.NET Core <see cref="TestServer" /> — an actual HTTP request/response round trip, not
///     an assertion on generated source text. Nothing in this repository tested this path before:
///     every gap here (most notably <see cref="ShouldReturnBadRequestGivenNestedBodyPropertyIsMalformed" />,
///     a regression test for a bug that previously only surfaced during manual HTTP probing) had no
///     automated coverage at all.
/// </summary>
public sealed class HttpBindingTests : IAsyncDisposable
{
    WebApplication? _app;

    /// <summary>ASP.NET Core challenges unauthenticated traffic before the startup gate rejects authorized route work.</summary>
    [Fact]
    public async Task ShouldPreserveAuthorizationGivenDependencyIsPending()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var gate = new HttpDependencyGate();
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddHttpTests();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _ = builder.Services.AddSingleton(gate);
        _ = builder.Services.AddPortia().RequireDependency<HttpStartupCheck>("test");
        _ = builder.Services.AddAuthentication("Audit").AddScheme<AuthenticationSchemeOptions, AuditAuthHandler>("Audit", null);
        _ = builder.Services.AddAuthorization();
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _ = _app.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}").RequireAuthorization();
        var path = $"/widgets/{Uuid.CreateVersion4()}";

        // Act
        var starting = _app.StartAsync(ct);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        using var client = _app.GetTestClient();
        using var denied = await client.GetAsync(path, ct);
        client.DefaultRequestHeaders.Add("X-Audit", "true");
        using var pending = await client.GetAsync(path, ct);
        gate.Release.SetResult();
        await starting.WaitAsync(TimeSpan.FromSeconds(5), ct);
        using var ready = await client.GetAsync(path, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, pending.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    }

    sealed class HttpDependencyGate
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    sealed class HttpStartupCheck(HttpDependencyGate gate) : IStartupDependency
    {
        public async ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct)
        {
            gate.Entered.TrySetResult();
            await gate.Release.Task.WaitAsync(ct);
            return StartupDependencyStatus.Ready;
        }
    }

    /// <summary>Queue acceptance carries the route identity through both authorization and enqueue metadata.</summary>
    [Fact]
    public async Task ShouldPreserveTypedIdentityGivenHttpQueueAcceptance()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var authorization = new IdentityAuthorizer();
        var client = await StartAsync(app =>
            app.MapPortiaPost<IdentifiedCommand>("/identified/{command_id}"), services =>
        {
            _ = services.AddSingleton<IRequestQueuePublisher>(publisher);
            _ = services.AddSingleton(authorization);
            _ = services.AddPortia().AddRequestHandler<IdentifiedCommandHandler>()
                .AddRequestAuthorizer<IdentityAuthorizer>();
        });
        var id = Uuid.CreateVersion4();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/identified/{id}")
        {
            Content = JsonContent.Create(new { }),
        };
        request.Headers.Add("Prefer", "respond-async");
        request.Headers.Add("Authorization", "Bearer carried");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        using var receipt = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(id.ToString(), receipt.RootElement.GetProperty("request_id").GetString());
        Assert.Equal(id, Assert.Single(publisher.Metadata).RequestId);
        Assert.Equal(id,
            Assert.IsType<IdentifiedCommand>(Assert.Single(publisher.Enqueued)).CommandId);
        Assert.Equal(id, authorization.LastRequestId);
    }

    /// <summary>A routed-only command still rejects a contradictory form identity.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldValidateFormDuplicateGivenRouteOnlyCommand(bool conflict)
    {
        // Arrange
        var client = await StartAsync(app =>
                app.MapPortiaPost<IdentifiedCommand>("/form-identity/{command_id}")
                    .DisableAntiforgery(),
            services =>
            {
                _ = services.AddSingleton<IRequestQueuePublisher>(new RecordingRequestQueuePublisher());
                _ = services.AddPortia().AddRequestHandler<IdentifiedCommandHandler>()
                    .AddRequestAuthorizer<IdentityAuthorizer>();
            });
        var id = Uuid.CreateVersion4();

        // Act
        var response = await client.PostAsync($"/form-identity/{id}",
            Form(("command_id", (conflict ? Uuid.CreateVersion4() : id).ToString())), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(conflict ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>A form body cannot contradict a typed value already supplied by the route.</summary>
    [Fact]
    public async Task ShouldRejectConflictingFormDuplicateGivenRoutedValue()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpUpdateWidget, string>("/duplicate/{widget_id}")
            .DisableAntiforgery());
        var id = Uuid.CreateVersion4();

        // Act
        var response = await client.PostAsync($"/duplicate/{id}",
            Form(("widget_id", Uuid.CreateVersion4().ToString()), ("name", "cog"), ("quantity", "2")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>
    ///     Verifies that a route token binds from the route and a non-matching parameter falls back
    ///     to the query string, on the same GET request.
    /// </summary>
    [Fact]
    public async Task ShouldBindRouteTokenAndFallBackToQueryGivenRouteAndQueryValues()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}"));
        var widgetId = Uuid.CreateVersion4();

        // Act
        var response = await client.GetAsync($"/widgets/{widgetId}?include_archived=true", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<string>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal($"{widgetId} (archived: True)", body);
    }

    /// <inheritdoc />
    [Fact]
    public async Task ShouldRunBindingPipelineAndResultHookGivenCustomBinding()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGet<HttpGetWidget, string>("/custom/{widget_id}", endpoint =>
            endpoint
                .Parameter<Uuid>("widget_id", PortiaHttpParameterLocation.Route)
                .Parameter<bool>("archived", PortiaHttpParameterLocation.Header, false)
                .OnBind(http => new HttpGetWidget(
                    Uuid.Parse((string)http.Request.RouteValues["widget_id"]!, CultureInfo.InvariantCulture),
                    bool.TryParse(http.Request.Headers["archived"], out var archived) && archived))
                .Produces(StatusCodes.Status302Found)
                .OnResult((_, result) => result.IsSuccess
                    ? Results.Redirect("/done?value=" + Uri.EscapeDataString(result.Value))
                    : null)));
        var widgetId = Uuid.CreateVersion4();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/custom/{widgetId}");
        request.Headers.Add("archived", "true");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal($"/done?value={Uri.EscapeDataString($"{widgetId} (archived: True)")}",
            response.Headers.Location?.OriginalString);
    }

    /// <summary>
    ///     Verifies the escape hatch for a request shape the default binder rejects: a complex filter
    ///     object on a GET is assembled by <c>OnBind</c> and still dispatched through the bus.
    /// </summary>
    [Fact]
    public async Task ShouldBindShapeGivenTypeUnsupportedByDefaultBinderWhenUsingOnBind()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGet<HttpSearchWidgets, string>("/search", endpoint => endpoint
            .Parameter<string>("name", PortiaHttpParameterLocation.Query)
            .Parameter<int>("limit", PortiaHttpParameterLocation.Query)
            .OnBind(http => new HttpSearchWidgets(new HttpWidgetFilter(
                http.Request.Query["name"].ToString(),
                int.Parse(http.Request.Query["limit"].ToString(), CultureInfo.InvariantCulture))))));

        // Act
        var response = await client.GetAsync("/search?name=gear&limit=3", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("gear:3", await response.Content.ReadFromJsonAsync<string>(cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Verifies a sign-in style flow: the default binder reads the form post, and after the
    ///     business operation succeeds the result hook sets a cookie and a header and redirects.
    /// </summary>
    [Fact]
    public async Task ShouldBindFormPostAndSetCookieAndRedirectGivenDefaultBinding()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/sign-in", endpoint =>
            endpoint
                .Produces(StatusCodes.Status302Found)
                .OnResult((http, result) =>
                {
                    if (!result.IsSuccess)
                        return null;

                    http.Response.Cookies.Append("session", result.Value,
                        new CookieOptions { HttpOnly = true, Secure = true });
                    http.Response.Headers["X-Signed-In"] = result.Value;
                    return Results.Redirect("/home");
                })).DisableAntiforgery());

        // Act
        var response = await client.PostAsync("/sign-in", Form(("value", "jeff")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/home", response.Headers.Location?.OriginalString);
        Assert.Equal("jeff", response.Headers.GetValues("X-Signed-In").Single());
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("session=jeff", cookie, StringComparison.Ordinal);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Verifies default binding cascades route, body, then query for each member: the body may be
    ///     a URL-encoded form, a multipart form, or JSON, with the same wire names, scalar parsing,
    ///     defaults, blank-field and checkbox handling, and a member the body omits comes from the query.
    /// </summary>
    [Fact]
    public async Task ShouldBindRouteAndBodyGivenFormOrJsonContent()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpUpdateWidget, string>("/widgets/{widget_id}")
            .DisableAntiforgery());
        var widgetId = Uuid.CreateVersion4();

        var urlEncoded = await client.PostAsync($"/widgets/{widgetId}?dry_run=true",
            Form(("name", "gear"), ("quantity", "3"), ("active", "on"), ("priority", "")), TestContext.Current.CancellationToken);
        using var multipartContent = new MultipartFormDataContent
        {
            { new StringContent("cog"), "name" },
            { new StringContent("4"), "quantity" },
            { new StringContent("7"), "priority" }
        };
        var multipart = await client.PostAsync($"/widgets/{widgetId}", multipartContent, TestContext.Current.CancellationToken);
        var json = await client.PostAsJsonAsync($"/widgets/{widgetId}?dry_run=true",
            new { name = "bolt", quantity = 5, active = true }, cancellationToken: TestContext.Current.CancellationToken);
        var bodyBeforeQuery = await client.PostAsJsonAsync($"/widgets/{widgetId}?dry_run=true&quantity=9",
            new { name = "nut", quantity = 6, active = false, dry_run = false }, cancellationToken: TestContext.Current.CancellationToken);
        var formBeforeQuery = await client.PostAsync($"/widgets/{widgetId}?name=query",
            Form(("name", "form"), ("quantity", "2")), TestContext.Current.CancellationToken);
        var queryOnly = await client.PostAsync($"/widgets/{widgetId}?name=washer&quantity=8&active=true", null, TestContext.Current.CancellationToken);
        // ASP.NET's checkbox helpers post the checkbox value followed by a hidden "false".
        var helperChecked = await client.PostAsync($"/widgets/{widgetId}",
            Form(("name", "pin"), ("quantity", "1"), ("active", "true"), ("active", "false")), TestContext.Current.CancellationToken);
        var helperUnchecked = await client.PostAsync($"/widgets/{widgetId}",
            Form(("name", "pin"), ("quantity", "1"), ("active", "false")), TestContext.Current.CancellationToken);

        // Act
        var jsonMissingActive =
            await client.PostAsJsonAsync($"/widgets/{widgetId}", new { name = "nut", quantity = 6 }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal($"{widgetId} gear 3 True none dry-run", await ReadSuccess(urlEncoded));
        Assert.Equal($"{widgetId} cog 4 False 7", await ReadSuccess(multipart));
        Assert.Equal($"{widgetId} bolt 5 True none dry-run", await ReadSuccess(json));
        Assert.Equal($"{widgetId} nut 6 False none", await ReadSuccess(bodyBeforeQuery));
        Assert.Equal($"{widgetId} form 2 False none", await ReadSuccess(formBeforeQuery));
        Assert.Equal($"{widgetId} washer 8 True none", await ReadSuccess(queryOnly));
        Assert.Equal($"{widgetId} pin 1 True none", await ReadSuccess(helperChecked));
        Assert.Equal($"{widgetId} pin 1 False none", await ReadSuccess(helperUnchecked));
        Assert.Equal(HttpStatusCode.BadRequest, jsonMissingActive.StatusCode);
    }

    /// <summary>
    ///     Verifies <c>FromQuery</c> binds a request member only from the query string, for both JSON
    ///     and form bodies, while the remaining members keep the route, body, query cascade.
    /// </summary>
    [Fact]
    public async Task ShouldBindMemberOnlyFromQueryGivenFromQueryMember()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpUpdateWidget, string>("/widgets/{widget_id}",
            endpoint => endpoint
                .FromQuery(x => x.DryRun)
                .FromQuery(x => x.Priority)).DisableAntiforgery());
        var widgetId = Uuid.CreateVersion4();

        var jsonQuery = await client.PostAsJsonAsync($"/widgets/{widgetId}?dry_run=true&priority=2",
            new { name = "gear", quantity = 1, active = true }, cancellationToken: TestContext.Current.CancellationToken);
        var jsonDefaults = await client.PostAsJsonAsync($"/widgets/{widgetId}",
            new { name = "gear", quantity = 1, active = true }, cancellationToken: TestContext.Current.CancellationToken);
        var formQuery = await client.PostAsync($"/widgets/{widgetId}?dry_run=true",
            Form(("name", "cog"), ("quantity", "2")), TestContext.Current.CancellationToken);

        // Act
        var invalidQuery = await client.PostAsJsonAsync($"/widgets/{widgetId}?dry_run=maybe",
            new { name = "gear", quantity = 1, active = true }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal($"{widgetId} gear 1 True 2 dry-run", await ReadSuccess(jsonQuery));
        Assert.Equal($"{widgetId} gear 1 True none", await ReadSuccess(jsonDefaults));
        Assert.Equal($"{widgetId} cog 2 False none dry-run", await ReadSuccess(formQuery));
        Assert.Equal(HttpStatusCode.BadRequest, invalidQuery.StatusCode);
    }

    /// <summary>
    ///     Verifies a <c>FromQuery</c> member has one source: the same value in a JSON or form body is
    ///     rejected rather than silently ignored, whether or not the query supplies it.
    /// </summary>
    [Theory]
    [InlineData("json", true)]
    [InlineData("json", false)]
    [InlineData("form", true)]
    [InlineData("form", false)]
    public async Task ShouldRejectRequestGivenQueryBoundValueSentInBody(string body, bool queried)
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpUpdateWidget, string>("/widgets/{widget_id}",
            endpoint => endpoint.FromQuery(x => x.DryRun)).DisableAntiforgery());
        var uri = $"/widgets/{Uuid.CreateVersion4()}" + (queried ? "?dry_run=true" : string.Empty);
        HttpContent content = body == "json"
            ? JsonContent.Create(new { name = "gear", quantity = 1, active = true, dry_run = true })
            : Form(("name", "gear"), ("quantity", "1"), ("dry_run", "true"));
        HttpContent withoutCopy = body == "json"
            ? JsonContent.Create(new { name = "gear", quantity = 1, active = true })
            : Form(("name", "gear"), ("quantity", "1"));
        var control = await client.PostAsync(uri, withoutCopy, TestContext.Current.CancellationToken);

        // Act
        var response = await client.PostAsync(uri, content, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(control.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>Verifies a required <c>FromQuery</c> member is not satisfied by the body.</summary>
    [Fact]
    public async Task ShouldRequireMemberInQueryGivenFromQueryMember()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpUpdateWidget, string>("/required-query/{widget_id}",
            endpoint => endpoint
                .FromQuery(x => x.Quantity)));
        var widgetId = Uuid.CreateVersion4();

        var missing = await client.PostAsJsonAsync($"/required-query/{widgetId}",
            new { name = "gear", quantity = 1, active = true }, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var supplied = await client.PostAsJsonAsync($"/required-query/{widgetId}?quantity=4",
            new { name = "gear", active = true }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal($"{widgetId} gear 4 True none", await ReadSuccess(supplied));
    }

    /// <summary>Verifies misdeclared <c>FromQuery</c> members fail when the route is mapped.</summary>
    [Fact]
    public void ShouldRejectDeclarationGivenInvalidFromQueryMemberWhenMapping()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.Services.AddHttpTests();

        // Act
        _app = builder.Build();

        // Assert
        var route = Assert.Throws<InvalidOperationException>(() => _app.MapPortiaPost<HttpUpdateWidget, string>(
            "/route/{widget_id}", endpoint => endpoint.FromQuery(x => x.WidgetId)));
        var complex = Assert.Throws<InvalidOperationException>(() => _app.MapPortiaPost<HttpCreateOrder, Uuid>(
            "/complex", endpoint => endpoint.FromQuery(x => x.Lines)));
        var custom = Assert.Throws<InvalidOperationException>(() => _app.MapPortiaPost<HttpOptionalBody, string>(
            "/custom", endpoint => endpoint.FromQuery(x => x.Value).NoInput().OnBind(_ => new HttpOptionalBody())));
        var nested = Assert.Throws<ArgumentException>(() => new PortiaEndpointConfiguration<HttpGetWidget, string>()
            .FromQuery(x => x.WidgetId.ToString()));
        var duplicate = Assert.Throws<InvalidOperationException>(() =>
            new PortiaEndpointConfiguration<HttpGetWidget, string>()
                .FromQuery(x => x.IncludeArchived).FromQuery(x => x.IncludeArchived));

        Assert.Contains("already bound from the route", route.Message, StringComparison.Ordinal);
        Assert.Contains("must be a string, enum, or TryParse scalar", complex.Message, StringComparison.Ordinal);
        Assert.Contains("OnBind", custom.Message, StringComparison.Ordinal);
        Assert.Contains("direct request member", nested.Message, StringComparison.Ordinal);
        Assert.Contains("more than once", duplicate.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies <c>FromHeader</c> binds a request member only from its HTTP header, for JSON, form,
    ///     and bodiless requests, while the remaining members keep the route, body, query cascade.
    /// </summary>
    [Fact]
    public async Task ShouldBindMemberOnlyFromHeaderGivenFromHeaderMember()
    {
        // Arrange
        var client = await StartAsync(app =>
        {
            _ = app.MapPortiaPost<HttpUpdateWidget, string>("/widgets/{widget_id}", endpoint => endpoint
                .FromHeader(x => x.DryRun, "Dry-Run")
                .FromHeader(x => x.Priority, "Widget-Priority")).DisableAntiforgery();
            _ = app.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}", endpoint => endpoint
                .FromHeader(x => x.IncludeArchived, "Include-Archived"));
        });
        var widgetId = Uuid.CreateVersion4();

        var jsonHeaders = await client.SendAsync(WithHeaders(HttpMethod.Post, $"/widgets/{widgetId}",
            JsonContent.Create(new { name = "gear", quantity = 1, active = true }),
            ("Dry-Run", "true"), ("Widget-Priority", "2")), TestContext.Current.CancellationToken);
        var jsonDefaults = await client.PostAsJsonAsync($"/widgets/{widgetId}",
            new { name = "gear", quantity = 1, active = true }, cancellationToken: TestContext.Current.CancellationToken);
        var formHeaders = await client.SendAsync(WithHeaders(HttpMethod.Post, $"/widgets/{widgetId}",
            Form(("name", "cog"), ("quantity", "2")), ("dry-run", "true"), ("Widget-Priority", "3")), TestContext.Current.CancellationToken);
        var bodiless = await client.SendAsync(WithHeaders(HttpMethod.Get, $"/widgets/{widgetId}", null,
            ("Include-Archived", "true")), TestContext.Current.CancellationToken);

        // Act
        var invalidHeader = await client.SendAsync(WithHeaders(HttpMethod.Post, $"/widgets/{widgetId}",
            JsonContent.Create(new { name = "gear", quantity = 1, active = true }), ("Dry-Run", "maybe")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal($"{widgetId} gear 1 True 2 dry-run", await ReadSuccess(jsonHeaders));
        Assert.Equal($"{widgetId} gear 1 True none", await ReadSuccess(jsonDefaults));
        Assert.Equal($"{widgetId} cog 2 False 3 dry-run", await ReadSuccess(formHeaders));
        Assert.Equal($"{widgetId} (archived: True)", await ReadSuccess(bodiless));
        Assert.Equal(HttpStatusCode.BadRequest, invalidHeader.StatusCode);
    }

    /// <summary>
    ///     Verifies a header-bound value is rejected when it also arrives in the body or query string,
    ///     or when its header is repeated, rather than one copy being silently ignored.
    /// </summary>
    [Theory]
    [InlineData("json")]
    [InlineData("form")]
    [InlineData("query")]
    [InlineData("repeated")]
    public async Task ShouldRejectRequestGivenHeaderBoundValueSentTwice(string duplicate)
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpUpdateWidget, string>("/widgets/{widget_id}",
            endpoint => endpoint.FromHeader(x => x.DryRun, "Dry-Run")).DisableAntiforgery());
        var uri = $"/widgets/{Uuid.CreateVersion4()}" + (duplicate == "query" ? "?dry_run=true" : string.Empty);
        HttpContent content = duplicate switch
        {
            "json" => JsonContent.Create(new { name = "gear", quantity = 1, active = true, dry_run = true }),
            "form" => Form(("name", "gear"), ("quantity", "1"), ("dry_run", "true")),
            _ => JsonContent.Create(new { name = "gear", quantity = 1, active = true })
        };
        using var request = WithHeaders(HttpMethod.Post, uri, content, ("Dry-Run", "true"));

        if (duplicate == "repeated")
            request.Headers.Add("Dry-Run", "false");

        var control = await client.SendAsync(WithHeaders(HttpMethod.Post, $"/widgets/{Uuid.CreateVersion4()}",
            JsonContent.Create(new { name = "gear", quantity = 1, active = true }), ("Dry-Run", "true")), TestContext.Current.CancellationToken);

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(control.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    ///     Verifies a required <c>FromHeader</c> member is satisfied only by its header, including a
    ///     form Boolean, which an absent checkbox would otherwise default to false.
    /// </summary>
    [Fact]
    public async Task ShouldRequireMemberInHeaderGivenFromHeaderMember()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpUpdateWidget, string>(
            "/required-header/{widget_id}", endpoint => endpoint
                .FromHeader(x => x.Quantity, "Widget-Quantity")
                .FromHeader(x => x.Active, "Widget-Active")).DisableAntiforgery());
        var widgetId = Uuid.CreateVersion4();

        var missingJson = await client.SendAsync(WithHeaders(HttpMethod.Post, $"/required-header/{widgetId}",
            JsonContent.Create(new { name = "gear" }), ("Widget-Active", "true")), TestContext.Current.CancellationToken);
        var missingFormBoolean = await client.SendAsync(WithHeaders(HttpMethod.Post,
            $"/required-header/{widgetId}", Form(("name", "gear")), ("Widget-Quantity", "4")), TestContext.Current.CancellationToken);
        var suppliedForm = await client.SendAsync(WithHeaders(HttpMethod.Post, $"/required-header/{widgetId}",
            Form(("name", "cog")), ("Widget-Quantity", "5"), ("Widget-Active", "false")), TestContext.Current.CancellationToken);

        // Act
        var supplied = await client.SendAsync(WithHeaders(HttpMethod.Post, $"/required-header/{widgetId}",
            JsonContent.Create(new { name = "gear" }), ("Widget-Quantity", "4"), ("Widget-Active", "true")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, missingJson.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missingFormBoolean.StatusCode);
        Assert.Equal($"{widgetId} cog 5 False none", await ReadSuccess(suppliedForm));
        Assert.Equal($"{widgetId} gear 4 True none", await ReadSuccess(supplied));
    }

    /// <summary>
    ///     Verifies a header-bound Boolean means the same thing whatever the body's content type: a
    ///     checkbox's <c>on</c> is a form convention and is not accepted from a header.
    /// </summary>
    [Theory]
    [InlineData("true", HttpStatusCode.OK)]
    [InlineData("on", HttpStatusCode.BadRequest)]
    public async Task ShouldParseHeaderBooleanAsScalarGivenFormBody(string value, HttpStatusCode status)
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpUpdateWidget, string>(
            "/header-boolean/{widget_id}", endpoint => endpoint
                .FromHeader(x => x.Active, "Widget-Active")).DisableAntiforgery());
        using var request = WithHeaders(HttpMethod.Post, $"/header-boolean/{Uuid.CreateVersion4()}",
            Form(("name", "gear"), ("quantity", "1")), ("Widget-Active", value));

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(status, response.StatusCode);
    }

    /// <summary>Verifies misdeclared <c>FromHeader</c> members fail when the route is mapped.</summary>
    [Fact]
    public void ShouldRejectDeclarationGivenInvalidFromHeaderMemberWhenMapping()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.Services.AddHttpTests();
        _app = builder.Build();

        // Act
        var route = Record.Exception(() => _app.MapPortiaPost<HttpUpdateWidget, string>(
            "/route/{widget_id}", endpoint => endpoint.FromHeader(x => x.WidgetId, "Widget-Id")));
        var complex = Record.Exception(() => _app.MapPortiaPost<HttpCreateOrder, Uuid>(
            "/complex", endpoint => endpoint.FromHeader(x => x.Lines, "Lines")));
        var custom = Record.Exception(() => _app.MapPortiaPost<HttpOptionalBody, string>(
            "/custom", endpoint => endpoint.FromHeader(x => x.Value, "Value").OnBind(_ => new HttpOptionalBody())));
        var both = Record.Exception(() => _app.MapPortiaGet<HttpGetWidget, string>(
            "/both/{widget_id}", endpoint => endpoint
                .FromQuery(x => x.IncludeArchived).FromHeader(x => x.IncludeArchived, "Include-Archived")));
        var nested = Record.Exception(() => new PortiaEndpointConfiguration<HttpGetWidget, string>()
            .FromHeader(x => x.WidgetId.ToString(), "Widget-Id"));
        var blank = Record.Exception(() => new PortiaEndpointConfiguration<HttpGetWidget, string>()
            .FromHeader(x => x.IncludeArchived, " "));
        var duplicateMember = Record.Exception(() => new PortiaEndpointConfiguration<HttpGetWidget, string>()
            .FromHeader(x => x.IncludeArchived, "Archived").FromHeader(x => x.IncludeArchived, "Include-Archived"));
        var duplicateHeader = Record.Exception(() => new PortiaEndpointConfiguration<HttpUpdateWidget, string>()
            .FromHeader(x => x.DryRun, "Widget-Flag").FromHeader(x => x.Active, "widget-flag"));

        // Assert
        Assert.Contains("already bound from the route",
            Assert.IsType<InvalidOperationException>(route).Message, StringComparison.Ordinal);
        Assert.Contains("must be a string, enum, or TryParse scalar",
            Assert.IsType<InvalidOperationException>(complex).Message, StringComparison.Ordinal);
        Assert.Contains("OnBind", Assert.IsType<InvalidOperationException>(custom).Message, StringComparison.Ordinal);
        Assert.Contains("both a query parameter and an HTTP header",
            Assert.IsType<InvalidOperationException>(both).Message, StringComparison.Ordinal);
        Assert.Contains("FromHeader requires a direct request member",
            Assert.IsType<ArgumentException>(nested).Message, StringComparison.Ordinal);
        _ = Assert.IsType<ArgumentException>(blank);
        Assert.Contains("more than once for 'IncludeArchived'",
            Assert.IsType<InvalidOperationException>(duplicateMember).Message, StringComparison.Ordinal);
        Assert.Contains("HTTP header 'widget-flag' is declared more than once",
            Assert.IsType<InvalidOperationException>(duplicateHeader).Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies an application-wide header binding applies to every request implementing the
    ///     contract without endpoint configuration, across JSON, form, bodiless and stream endpoints,
    ///     and leaves requests outside the contract alone.
    /// </summary>
    [Fact]
    public async Task ShouldBindContractMemberFromHeaderGivenApplicationWideHeaderBinding()
    {
        // Arrange
        var client = await StartAsync(app =>
        {
            _ = app.MapPortiaGet<HttpTenantScopedGet, string>("/scoped");
            _ = app.MapPortiaPost<HttpTenantScopedUpdate, string>("/scoped").DisableAntiforgery();
            _ = app.MapPortiaGetStream<HttpTenantScopedList, string>("/scoped/items");
            _ = app.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}");
        }, BindTenantHeader);
        var widgetId = Uuid.CreateVersion4();

        var bodiless = await client.SendAsync(WithHeaders(HttpMethod.Get, "/scoped?name=gear", null,
            ("Tenant-Id", "acme")), TestContext.Current.CancellationToken);
        var json = await client.SendAsync(WithHeaders(HttpMethod.Post, "/scoped",
            JsonContent.Create(new { name = "gear", active = true }), ("tenant-id", "acme")), TestContext.Current.CancellationToken);
        var form = await client.SendAsync(WithHeaders(HttpMethod.Post, "/scoped",
            Form(("name", "cog"), ("active", "on")), ("Tenant-Id", "globex")), TestContext.Current.CancellationToken);
        var stream = await client.SendAsync(WithHeaders(HttpMethod.Get, "/scoped/items", null,
            ("Tenant-Id", "acme")), TestContext.Current.CancellationToken);
        var outsideContract = await client.GetAsync($"/widgets/{widgetId}", TestContext.Current.CancellationToken);

        // Act
        var missing = await client.GetAsync("/scoped?name=gear", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("acme:gear", await ReadSuccess(bodiless));
        Assert.Equal("acme:gear:True", await ReadSuccess(json));
        Assert.Equal("globex:cog:True", await ReadSuccess(form));
        Assert.Equal(["acme"], await stream.Content.ReadFromJsonAsync<List<string>>(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal($"{widgetId} (archived: False)", await ReadSuccess(outsideContract));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    /// <summary>
    ///     Verifies an application-wide header member has one source: a copy in the query string or
    ///     in a JSON or form body is rejected even though the header was sent.
    /// </summary>
    [Theory]
    [InlineData("query")]
    [InlineData("json")]
    [InlineData("form")]
    public async Task ShouldRejectRequestGivenApplicationWideHeaderValueSentElsewhere(string duplicate)
    {
        // Arrange
        var client = await StartAsync(app =>
            app.MapPortiaPost<HttpTenantScopedUpdate, string>("/scoped").DisableAntiforgery(), BindTenantHeader);
        var uri = duplicate == "query" ? "/scoped?tenant=acme" : "/scoped";
        HttpContent content = duplicate switch
        {
            "json" => JsonContent.Create(new { name = "gear", tenant = "acme" }),
            "form" => Form(("name", "gear"), ("tenant", "acme")),
            _ => JsonContent.Create(new { name = "gear" })
        };

        var control = await client.SendAsync(WithHeaders(HttpMethod.Post, "/scoped",
            JsonContent.Create(new { name = "gear" }), ("Tenant-Id", "acme")), TestContext.Current.CancellationToken);

        // Act
        var response = await client.SendAsync(WithHeaders(HttpMethod.Post, uri, content, ("Tenant-Id", "acme")), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(control.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    ///     Verifies an application-wide header binding is not overridden per endpoint: a route token,
    ///     <c>FromQuery</c>, or a different header for the member fails mapping, as does a request
    ///     whose contract member is not constructor-bound or not scalar.
    /// </summary>
    [Fact]
    public void ShouldRejectMappingGivenApplicationWideHeaderBindingConflict()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        BindTenantHeader(builder.Services);
        _ = builder.Services.Configure<PortiaHttpOptions>(http =>
            http.FromHeader<IHttpLinesScoped>(x => x.Lines, "Order-Lines"));
        _ = builder.Services.AddHttpTests();
        _app = builder.Build();

        // Act
        var route = Record.Exception(() => _app.MapPortiaGet<HttpTenantScopedGet, string>("/tenants/{tenant}"));
        var query = Record.Exception(() => _app.MapPortiaPost<HttpTenantScopedUpdate, string>(
            "/query", endpoint => endpoint.FromQuery(x => x.Tenant)));
        var otherHeader = Record.Exception(() => _app.MapPortiaGetStream<HttpTenantScopedList, string>(
            "/other-header", endpoint => endpoint.FromHeader(x => x.Tenant, "Other-Tenant")));
        var computed = Record.Exception(() => _app.MapPortiaGet<HttpTenantScopedComputed, string>("/computed"));
        var complex = Record.Exception(() => _app.MapPortiaPost<HttpCreateOrder, Uuid>("/complex"));

        // Assert
        Assert.Contains("cannot bind from the route",
            Assert.IsType<InvalidOperationException>(route).Message, StringComparison.Ordinal);
        Assert.Contains("cannot also be declared FromQuery",
            Assert.IsType<InvalidOperationException>(query).Message, StringComparison.Ordinal);
        Assert.Contains("'Tenant-Id'",
            Assert.IsType<InvalidOperationException>(otherHeader).Message, StringComparison.Ordinal);
        Assert.Contains("is not a constructor-bound request member",
            Assert.IsType<InvalidOperationException>(computed).Message, StringComparison.Ordinal);
        Assert.Contains("must be a string, enum, or TryParse scalar",
            Assert.IsType<InvalidOperationException>(complex).Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies the two allowed endpoint declarations beside an application-wide binding: a custom
    ///     binder owns all of its inputs, and repeating the same header on the endpoint is redundant
    ///     rather than a conflict.
    /// </summary>
    [Fact]
    public async Task ShouldKeepEndpointDeclarationGivenCustomBinderOrSameApplicationWideHeader()
    {
        // Arrange
        var client = await StartAsync(app =>
        {
            _ = app.MapPortiaGet<HttpTenantScopedGet, string>("/custom", endpoint => endpoint
                .Parameter<string>("tenant", PortiaHttpParameterLocation.Query)
                .OnBind(http => new HttpTenantScopedGet(new TenantId(http.Request.Query["tenant"].ToString()))));
            _ = app.MapPortiaPost<HttpTenantScopedUpdate, string>("/same", endpoint => endpoint
                .FromHeader(x => x.Tenant, "tenant-id"));
        }, BindTenantHeader);

        var custom = await client.GetAsync("/custom?tenant=acme", TestContext.Current.CancellationToken);

        // Act
        var same = await client.SendAsync(WithHeaders(HttpMethod.Post, "/same",
            JsonContent.Create(new { name = "gear" }), ("Tenant-Id", "acme")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("acme:none", await ReadSuccess(custom));
        Assert.Equal("acme:gear:False", await ReadSuccess(same));
    }

    /// <summary>
    ///     Verifies a header-bound member is part of the request that is queued under
    ///     <c>Prefer: respond-async</c>, so the worker sees the value the caller sent.
    /// </summary>
    [Fact]
    public async Task ShouldEnqueueHeaderBoundValueGivenPreferRespondAsync()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpTenantScopedCommand>("/scoped-queue"),
            services =>
            {
                BindTenantHeader(services);
                _ = services.AddSingleton<IRequestQueuePublisher>(publisher);
            });
        using var request = WithHeaders(HttpMethod.Post, "/scoped-queue", JsonContent.Create(new { name = "gear" }),
            ("Tenant-Id", "acme"), ("Prefer", "respond-async"), ("Authorization", "Bearer carried"));

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = Assert.IsType<HttpTenantScopedCommand>(Assert.Single(publisher.Enqueued));
        Assert.Equal(new TenantId("acme"), queued.Tenant);
        Assert.Equal("gear", queued.Name);
    }

    /// <summary>
    ///     Verifies a header name is validated when declared, per endpoint or application-wide: it must
    ///     be an HTTP token and cannot be a credential, a header OpenAPI ignores as a parameter, or one
    ///     Portia interprets itself.
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("Tenant Id", false)]
    [InlineData("Tenant:Id", false)]
    [InlineData("Authorization", false)]
    [InlineData("proxy-authorization", false)]
    [InlineData("Cookie", false)]
    [InlineData("Accept", false)]
    [InlineData("Content-Type", false)]
    [InlineData("Prefer", false)]
    [InlineData("", true)]
    [InlineData("Tenant Id", true)]
    [InlineData("Tenant:Id", true)]
    [InlineData("Authorization", true)]
    [InlineData("proxy-authorization", true)]
    [InlineData("Cookie", true)]
    [InlineData("Accept", true)]
    [InlineData("Content-Type", true)]
    [InlineData("Prefer", true)]
    public void ShouldRejectHeaderNameGivenInvalidOrReservedName(string name, bool applicationWide)
    {
        // Arrange
        Action declare = applicationWide
            ? () => new PortiaHttpOptions().FromHeader<IHttpTenantScoped>(x => x.Tenant, name)
            : () => new PortiaEndpointConfiguration<HttpGetWidget, string>().FromHeader(x => x.IncludeArchived, name);

        // Act
        var exception = Record.Exception(declare);

        // Assert
        _ = Assert.IsAssignableFrom<ArgumentException>(exception);
    }

    /// <summary>Verifies a misdeclared application-wide header binding fails when it is declared.</summary>
    [Fact]
    public void ShouldRejectDeclarationGivenInvalidApplicationWideHeaderBinding()
    {
        // Arrange
        var options = new PortiaHttpOptions().FromHeader<IHttpTenantScoped>(x => x.Tenant, "Tenant-Id");

        // Act
        var nested = Record.Exception(() =>
            new PortiaHttpOptions().FromHeader<IHttpTenantScoped>(x => x.Tenant.Value, "Tenant-Id"));
        var duplicateMember = Record.Exception(() =>
            options.FromHeader<IHttpTenantScoped>(x => x.Tenant, "Other-Tenant"));

        // Assert
        Assert.Contains("FromHeader requires a direct contract member",
            Assert.IsType<ArgumentException>(nested).Message, StringComparison.Ordinal);
        Assert.Contains("is declared more than once",
            Assert.IsType<InvalidOperationException>(duplicateMember).Message, StringComparison.Ordinal);
    }

    /// <summary>Verifies form fields get the same validation as query values.</summary>
    [Theory]
    [InlineData("name=gear")]
    [InlineData("name=gear&quantity=many")]
    [InlineData("name=gear&quantity=")]
    [InlineData("name=gear&quantity=1&quantity=2")]
    [InlineData("name=gear&quantity=1&active=maybe")]
    [InlineData("name=gear&quantity=1&active=true&active=maybe")]
    public async Task ShouldRejectRequestGivenInvalidFormFields(string form)
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpUpdateWidget, string>("/widgets/{widget_id}")
            .DisableAntiforgery());

        // Act
        var response = await client.PostAsync($"/widgets/{Uuid.CreateVersion4()}",
            new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>Verifies a body with complex members stays JSON-only, refusing a form as an unsupported media type.</summary>
    [Fact]
    public async Task ShouldRejectFormPostGivenComplexBody()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpCreateOrder, Uuid>("/orders"));

        // Act
        var response = await client.PostAsync("/orders", Form(("lines", "x")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    /// <summary>
    ///     Verifies a registered antiforgery service guards default form binding: a missing token is
    ///     rejected, a valid token binds, JSON is unaffected, and an endpoint can opt out.
    /// </summary>
    [Fact]
    public async Task ShouldValidateAntiforgeryGivenFormPostWhenAntiforgeryRegistered()
    {
        // Arrange
        var client = await StartAsync(app =>
        {
            _ = app.MapGet("/token", (HttpContext http, IAntiforgery antiforgery) =>
            {
                var tokens = antiforgery.GetAndStoreTokens(http);
                return Results.Text($"{tokens.FormFieldName}={tokens.RequestToken}");
            });
            _ = app.MapPortiaPost<HttpOptionalBody, string>("/guarded-form");
            _ = app.MapPortiaPost<HttpUpdateWidget, string>("/open-form/{widget_id}").DisableAntiforgery();
        }, services => services.AddAntiforgery());

        var missing = await client.PostAsync("/guarded-form", Form(("value", "x")), TestContext.Current.CancellationToken);
        var json = await client.PostAsJsonAsync("/guarded-form", new { value = "json" }, cancellationToken: TestContext.Current.CancellationToken);
        var widgetId = Uuid.CreateVersion4();
        var optedOut = await client.PostAsync($"/open-form/{widgetId}", Form(("name", "open"), ("quantity", "1")), TestContext.Current.CancellationToken);

        var tokenResponse = await client.GetAsync("/token", TestContext.Current.CancellationToken);
        var field = (await tokenResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Split('=', 2);
        using var valid = new HttpRequestMessage(HttpMethod.Post, "/guarded-form")
        {
            Content = Form(("value", "valid"), (field[0], field[1]))
        };
        valid.Headers.Add("Cookie",
            tokenResponse.Headers.GetValues("Set-Cookie").Select(cookie => cookie.Split(';')[0]));

        // Act
        var accepted = await client.SendAsync(valid, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("json", await ReadSuccess(json));
        Assert.Equal($"{widgetId} open 1 False none", await ReadSuccess(optedOut));
        Assert.Equal("valid", await ReadSuccess(accepted));
    }

    /// <summary>
    ///     Verifies default form binding fails closed without an antiforgery service: a cross-site
    ///     forgeable form post is rejected as an unsupported media type, JSON still binds, and an
    ///     endpoint that calls <c>DisableAntiforgery()</c> accepts forms explicitly.
    /// </summary>
    [Fact]
    public async Task ShouldRejectFormPostsGivenAntiforgeryIsNotRegistered()
    {
        // Arrange
        var client = await StartAsync(app =>
        {
            _ = app.MapPortiaPost<HttpOptionalBody, string>("/unguarded-form");
            _ = app.MapPortiaPost<HttpUpdateWidget, string>("/open-form/{widget_id}").DisableAntiforgery();
        });
        var widgetId = Uuid.CreateVersion4();

        var urlEncoded = await client.PostAsync("/unguarded-form", Form(("value", "x")), TestContext.Current.CancellationToken);
        using var multipartContent = new MultipartFormDataContent { { new StringContent("x"), "value" } };
        var multipart = await client.PostAsync("/unguarded-form", multipartContent, TestContext.Current.CancellationToken);
        var json = await client.PostAsJsonAsync("/unguarded-form", new { value = "json" }, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var optedOut = await client.PostAsync($"/open-form/{widgetId}", Form(("name", "open"), ("quantity", "1")), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, urlEncoded.StatusCode);
        Assert.Equal("application/problem+json", urlEncoded.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, multipart.StatusCode);
        Assert.Equal("json", await ReadSuccess(json));
        Assert.Equal($"{widgetId} open 1 False none", await ReadSuccess(optedOut));
    }

    /// <summary>
    ///     Verifies default JSON binding refuses every body a cross-site page can send without a CORS
    ///     preflight, even where antiforgery guards forms: a <c>text/plain</c> body holding valid JSON,
    ///     an empty <c>text/plain</c> body on an optional request, and an untyped JSON body of known or
    ///     unknown length are 415,
    ///     while declared JSON media types and bodiless posts still bind.
    /// </summary>
    [Fact]
    public async Task ShouldRejectBodyGivenCrossSiteBrowserRequestWithoutPreflight()
    {
        // Arrange
        var client = await StartAsync(app =>
        {
            _ = app.MapPortiaPost<HttpOptionalBody, string>("/optional");
            _ = app.MapPortiaPost<HttpUpdateWidget, string>("/widgets/{widget_id}");
        }, services => services.AddAntiforgery());
        var widgetId = Uuid.CreateVersion4();

        var plainJson = await client.PostAsync($"/widgets/{widgetId}", new StringContent(
            /*lang=json,strict*/ """{"name":"gear","quantity":1,"active":true}""", Encoding.UTF8, "text/plain"), TestContext.Current.CancellationToken);
        var plainEmpty = await client.PostAsync("/optional", new StringContent("", Encoding.UTF8, "text/plain"), TestContext.Current.CancellationToken);
        var untypedJson = await client.PostAsync("/optional",
            new ByteArrayContent( /*lang=json,strict*/ """{"value":"untyped"}"""u8.ToArray()), TestContext.Current.CancellationToken);
        using var untypedChunkedContent =
            new UnknownLengthContent( /*lang=json,strict*/ """{"value":"chunked"}"""u8.ToArray());
        var untypedChunked = await client.PostAsync("/optional", untypedChunkedContent, TestContext.Current.CancellationToken);
        var suffixJson = await client.PostAsync("/optional", new StringContent(
            /*lang=json,strict*/ """{"value":"suffix"}""", Encoding.UTF8, "application/merge-patch+json"), TestContext.Current.CancellationToken);

        // Act
        var bodiless = await client.PostAsync("/optional", null, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, plainJson.StatusCode);
        Assert.Equal("application/problem+json", plainJson.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, plainEmpty.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, untypedJson.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, untypedChunked.StatusCode);
        Assert.Equal("suffix", await ReadSuccess(suffixJson));
        Assert.Equal("fallback", await ReadSuccess(bodiless));
    }

    static FormUrlEncodedContent Form(params (string Name, string Value)[] fields) =>
        new(fields.Select(field => new KeyValuePair<string, string>(field.Name, field.Value)));

    static void BindTenantHeader(IServiceCollection services) =>
        services.Configure<PortiaHttpOptions>(http => http.FromHeader<IHttpTenantScoped>(x => x.Tenant, "Tenant-Id"));

    static HttpRequestMessage WithHeaders(
        HttpMethod method,
        string uri,
        HttpContent? content,
        params (string Name, string Value)[] headers
    )
    {
        var request = new HttpRequestMessage(method, uri) { Content = content };

        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);

        return request;
    }

    static async Task<string?> ReadSuccess(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode,
            $"Expected success, received {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<string>();
    }

    /// <summary>
    ///     Verifies a result hook can add headers and cookies around the default binding and default
    ///     JSON response by returning <see langword="null" />.
    /// </summary>
    [Fact]
    public async Task ShouldKeepDefaultBindingAndResponseGivenResultHookOnlyAddsHeadersAndCookies()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGet<HttpGetWidget, string>("/decorated/{widget_id}",
            endpoint => endpoint
                .OnResult((http, result) =>
                {
                    http.Response.Headers.CacheControl = "no-store";
                    http.Response.Cookies.Append("last_widget", result.Value, new CookieOptions { Secure = true });
                    return null;
                })));
        var widgetId = Uuid.CreateVersion4();

        // Act
        var response = await client.GetAsync($"/decorated/{widgetId}?include_archived=true", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"{widgetId} (archived: True)", await response.Content.ReadFromJsonAsync<string>(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("last_widget=", cookie, StringComparison.Ordinal);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Verifies a custom-bound request still goes through authorization, and a no-result endpoint's
    ///     hook can redirect a failure while adjusting cookies around the default success response.
    /// </summary>
    [Fact]
    public async Task ShouldAuthorizeRequestAndLetResultHookHandleOutcomeGivenCustomBoundRequest()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpGuardedAction>("/sign-out", endpoint => endpoint
            .NoInput()
            .OnBind(_ => new HttpGuardedAction())
            .OnResult((http, result) =>
            {
                if (!result.IsSuccess)
                    return result.Error.Kind == RequestErrorKind.Forbidden ? Results.Redirect("/login") : null;

                http.Response.Cookies.Delete("session");
                return null;
            })));

        var denied = await client.PostAsync("/sign-out", null, TestContext.Current.CancellationToken);
        using var permitted = new HttpRequestMessage(HttpMethod.Post, "/sign-out");
        permitted.Headers.Add("X-Debug-Permission", "http:guarded");

        // Act
        var allowed = await client.SendAsync(permitted, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Found, denied.StatusCode);
        Assert.Equal("/login", denied.Headers.Location?.OriginalString);
        Assert.False(denied.Headers.Contains("Set-Cookie"));
        Assert.True(allowed.IsSuccessStatusCode, $"Expected success, received {(int)allowed.StatusCode}");
        Assert.StartsWith("session=;", Assert.Single(allowed.Headers.GetValues("Set-Cookie")),
            StringComparison.Ordinal);
    }

    /// <inheritdoc />
    [Fact]
    public async Task ShouldValidateRouteParametersGivenCompleteGroupedPattern()
    {
        // Arrange
        var client = await StartAsync(app => app.MapGroup("/tenants/{tenant_id}")
            .MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}", endpoint => endpoint
                .Parameter<string>("tenant_id", PortiaHttpParameterLocation.Route)
                .Parameter<Uuid>("widget_id", PortiaHttpParameterLocation.Route)
                .OnBind(http => new HttpGetWidget(
                    Uuid.Parse((string)http.Request.RouteValues["widget_id"]!, CultureInfo.InvariantCulture)))));
        var widgetId = Uuid.CreateVersion4();

        // Act
        var response = await client.GetAsync($"/tenants/acme/widgets/{widgetId}", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <inheritdoc />
    [Fact]
    public void ShouldRejectMappingGivenDuplicateCustomBodyContentTypes()
    {
        // Arrange
        var configuration = new PortiaEndpointConfiguration<HttpSendPing>();

        // Act
        var exception = Record.Exception(() => configuration.Accepts<string>(
            "application/json", additionalContentTypes: "APPLICATION/JSON"));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
    }

    /// <inheritdoc />
    [Fact]
    public async Task ShouldApplyBodyLimitBeforeBinderGivenCustomBinder()
    {
        // Arrange
        var binderCalled = false;
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/custom-body", endpoint =>
                endpoint
                    .Accepts<string>("text/plain")
                    .OnBind(_ =>
                    {
                        binderCalled = true;
                        return new HttpOptionalBody();
                    })),
            services => services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 1));

        // Act
        var response = await client.PostAsync("/custom-body", new StringContent("too large"), TestContext.Current.CancellationToken);

        // Assert
        Assert.False(binderCalled);
        Assert.True(response.StatusCode == HttpStatusCode.RequestEntityTooLarge,
            $"Expected 413, received {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
    }

    /// <summary>
    ///     Verifies a chunked form body over the limit is a 413 when the server enforces the body size
    ///     itself, as Kestrel does once Portia lowers <see cref="IHttpMaxRequestBodySizeFeature" />.
    /// </summary>
    [Fact]
    public async Task ShouldReturnPayloadTooLargeGivenServerRejectsChunkedFormBody()
    {
        // Arrange
        var client = await StartAsync(app =>
            {
                UseServerEnforcedBodyLimit(app, null);
                _ = app.MapPortiaPost<HttpUpdateWidget, string>("/server-limited-form/{widget_id}")
                    .DisableAntiforgery();
            },
            services => services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 24));
        var widgetId = Uuid.CreateVersion4();
        using var small = new UnknownLengthContent("name=gear&quantity=1"u8.ToArray());
        small.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        using var large = new UnknownLengthContent("name=gear&quantity=1&active=true"u8.ToArray());
        large.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");

        using var accepted = await client.PostAsync($"/server-limited-form/{widgetId}", small, TestContext.Current.CancellationToken);

        // Act
        using var rejected = await client.PostAsync($"/server-limited-form/{widgetId}", large, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal($"{widgetId} gear 1 False none", await ReadSuccess(accepted));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
    }

    /// <summary>An antiforgery form read must preserve an underlying unknown-length body-limit failure as 413.</summary>
    [Fact]
    public async Task ShouldPreservePayloadTooLargeGivenAntiforgeryReadsChunkedFormBody()
    {
        // Arrange
        var client = await StartAsync(app =>
            {
                UseServerEnforcedBodyLimit(app, null);
                _ = app.MapPortiaPost<HttpUpdateWidget, string>("/antiforgery-limited-form/{widget_id}");
            },
            services =>
            {
                _ = services.AddAntiforgery();
                _ = services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 24);
            });
        using var large = new UnknownLengthContent("name=gear&quantity=1&active=true"u8.ToArray());
        large.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");

        // Act
        using var response = await client.PostAsync(
            $"/antiforgery-limited-form/{Uuid.CreateVersion4()}", large, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    /// <summary>Verifies a JSON body rejected by the server's own body size limit is a 413.</summary>
    [Fact]
    public async Task ShouldReturnPayloadTooLargeGivenServerRejectsJsonBody()
    {
        // Arrange
        var client = await StartAsync(app =>
        {
            UseServerEnforcedBodyLimit(app, 8);
            _ = app.MapPortiaPost<HttpUpdateWidget, string>("/server-limited-json/{widget_id}");
        });
        using var content = new UnknownLengthContent("""{"name":"gear","quantity":1,"active":true}"""u8.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        // Act
        using var response = await client.PostAsync($"/server-limited-json/{Uuid.CreateVersion4()}", content, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    /// <summary>Verifies the generated binder accepts the UTF-8 preamble allowed by stream parsing.</summary>
    [Fact]
    public async Task ShouldBindJsonGivenAnOptionalUtf8Preamble()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/preamble"));
        using var content = new UnknownLengthContent("\uFEFF{\"value\":\"bound\"}"u8.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var ct = TestContext.Current.CancellationToken;

        // Act
        using var response = await client.PostAsync("/preamble", content, ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"bound\"", await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>The generated binder applies the limit through the end of a chunked JSON body.</summary>
    [Fact]
    public async Task ShouldRejectOversizedBodyGivenAValidJsonPrefix()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/bounded-json"),
            services => services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 32));
        var payload = Encoding.UTF8.GetBytes("""{"value":"bound"}""" + new string(' ', 128));
        using var content = new UnknownLengthContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var ct = TestContext.Current.CancellationToken;

        // Act
        using var response = await client.PostAsync("/bounded-json", content, ct);

        // Assert
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    // Emulates Kestrel: the transport itself throws a 413 BadHttpRequestException once the received
    // body exceeds IHttpMaxRequestBodySizeFeature, before the excess bytes reach any wrapping stream.
    static void UseServerEnforcedBodyLimit(IEndpointRouteBuilder app, long? maximum) =>
        _ = ((IApplicationBuilder)app).Use(async (context, next) =>
        {
            var feature = new TestMaxRequestBodySizeFeature(maximum, false);
            context.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);
            context.Request.Body = new ServerLimitedStream(context.Request.Body, feature);
            await next(context);
        });

    /// <inheritdoc />
    [Fact]
    public async Task ShouldApplyBodyLimitGivenChunkedCustomBinderReads()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/custom-chunked", endpoint =>
                endpoint
                    .Accepts<Stream>("application/octet-stream")
                    .OnBind(async (http, ct) =>
                    {
                        using var reader = new StreamReader(http.Request.Body);
                        _ = await reader.ReadToEndAsync(ct);
                        return new HttpOptionalBody();
                    })),
            services => services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 8));

        // Act
        using var response = await client.PostAsync("/custom-chunked", new UnknownLengthContent(new byte[9]), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    /// <summary>Verifies unread chunked data cannot bypass the declared custom-body limit.</summary>
    [Fact]
    public async Task ShouldRejectChunkedBodyBeforePartialBinderReadGivenCustomBody()
    {
        // Arrange
        var binderCalled = false;
        var resultCalled = false;
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/custom-chunked-prefix",
                endpoint => endpoint
                    .Accepts<Stream>("application/octet-stream")
                    .OnBind(async (http, ct) =>
                    {
                        binderCalled = true;
                        var prefix = new byte[1];
                        _ = await http.Request.Body.ReadAsync(prefix, ct);
                        return new HttpOptionalBody();
                    })
                    .OnResult((_, _) =>
                    {
                        resultCalled = true;
                        return null;
                    })),
            services => services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 8));

        // Act
        using var response = await client.PostAsync("/custom-chunked-prefix", new UnknownLengthContent(new byte[9]), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.False(binderCalled);
        Assert.False(resultCalled);
    }

    /// <inheritdoc />
    [Fact]
    public async Task ShouldAllowChunkedBodyGivenCustomBodyAtLimit()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/custom-chunked-limit",
                endpoint => endpoint
                    .Accepts<Stream>("application/octet-stream")
                    .OnBind(async (http, ct) =>
                    {
                        using var reader = new StreamReader(http.Request.Body);
                        _ = await reader.ReadToEndAsync(ct);
                        return new HttpOptionalBody();
                    })),
            services => services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 8));

        // Act
        using var response = await client.PostAsync("/custom-chunked-limit", new UnknownLengthContent(new byte[8]), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Portia tightens, but never relaxes, the web server's request-body limit.</summary>
    [Theory]
    [InlineData(null, false, 8L)]
    [InlineData(16L, false, 8L)]
    [InlineData(4L, false, 4L)]
    [InlineData(16L, true, 16L)]
    public void ShouldRespectServerBodyLimitGivenStricterOrReadOnlyLimit(
        long? serverMaximum,
        bool readOnly,
        long expected
    )
    {
        // Arrange
        using var services = new ServiceCollection()
            .Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 8)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var feature = new TestMaxRequestBodySizeFeature(serverMaximum, readOnly);
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);

        // Act
        PortiaHttpBinding.EnsureBodyWithinLimit(context);

        // Assert
        Assert.Equal(expected, feature.MaxRequestBodySize);
    }

    /// <inheritdoc />
    [Fact]
    public async Task ShouldMapToBadRequestGivenCustomFormatFailure()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGet<HttpGetWidget, string>("/custom-format/{widget_id}",
            endpoint => endpoint
                .Parameter<Uuid>("widget_id", PortiaHttpParameterLocation.Route)
                .OnBind(http => new HttpGetWidget(
                    Uuid.Parse((string)http.Request.RouteValues["widget_id"]!, CultureInfo.InvariantCulture)))));

        // Act
        var response = await client.GetAsync("/custom-format/not-a-uuid", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <inheritdoc />
    [Fact]
    public void ShouldFreezeConfigurationGivenEndpointAlreadyMapped()
    {
        // Arrange
        PortiaEndpointConfiguration<HttpOptionalBody, string>? captured = null;
        var builder = WebApplication.CreateBuilder();
        _ = builder.Services.AddHttpTests();
        _app = builder.Build();

        // Act
        _ = _app.MapPortiaPost<HttpOptionalBody, string>("/frozen", endpoint =>
        {
            captured = endpoint;
            _ = endpoint.NoInput().OnBind(_ => new HttpOptionalBody());
        });

        // Assert
        var configuration = Assert.IsType<PortiaEndpointConfiguration<HttpOptionalBody, string>>(captured);

        foreach (var mutation in new Action[]
                 {
                     () => configuration.OnBind(_ => new HttpOptionalBody()),
                     () => configuration.OnResult((_, _) => null),
                     () => configuration.Accepts<string>("text/plain"),
                     () => configuration.Parameter<string>("value", PortiaHttpParameterLocation.Query),
                     () => configuration.NoInput(),
                     () => configuration.Produces(StatusCodes.Status201Created)
                 })
        {
            var error = Assert.Throws<InvalidOperationException>(mutation);
            Assert.Equal("Endpoint configuration cannot be changed after mapping.", error.Message);
        }
    }

    /// <inheritdoc />
    [Fact]
    public async Task ShouldRequireResultHookGivenDeclaredSuccessResponse()
    {
        // Arrange
        var configuration = new PortiaEndpointConfiguration<HttpOptionalBody, string>();
        _ = configuration.Produces(StatusCodes.Status302Found).OnResult((_, _) => null);

        // Act
        configuration.Validate();

        // Assert
        var handler = Assert.IsType<Func<HttpContext, Result<string>, CancellationToken, ValueTask<IResult?>>>(
            configuration.ResultHandler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await handler(new DefaultHttpContext(), Result<string>.Success("done"), TestContext.Current.CancellationToken));
        var failureResponse = await handler(new DefaultHttpContext(), Result<string>.Failure(
            new RequestError(RequestErrorKind.NotFound, "missing")), TestContext.Current.CancellationToken);

        Assert.Equal(
            "OnResult must return a response for a successful result when a custom success response is declared.",
            error.Message);
        Assert.Null(failureResponse);
    }

    /// <inheritdoc />
    [Fact]
    public async Task ShouldRejectStartupGivenInvalidGroupedCustomRoute()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddHttpTests();
        var scheduler = new RecordingStartupScheduler();
        _ = builder.Services.AddSingleton<IRequestScheduler>(scheduler);
        _ = builder.Services.AddSingleton(TestJson.Catalog(RequestTransportId.Schedule, typeof(FitzHostedRequest)));
        _ = builder.Services.AddPortia()
            .AddRequestSchedule(new FitzHostedRequest(),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.System)
                {
                    RouteValues = new RequestRouteValues("started")
                })
            .AddWorkers();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();

        // Act
        _ = _app.MapGroup("/tenants/{tenant_id}")
            .MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}", endpoint => endpoint
                .Parameter<Uuid>("widget_id", PortiaHttpParameterLocation.Route)
                .OnBind(http => new HttpGetWidget(
                    Uuid.Parse((string)http.Request.RouteValues["widget_id"]!, CultureInfo.InvariantCulture))));

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _app.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Custom route parameters must exactly match", error.Message, StringComparison.Ordinal);
        Assert.Empty(scheduler.Requests);
    }

    /// <summary>A grouped create route must validate before startup work can run.</summary>
    [Fact]
    public async Task ShouldHoldStartupScheduleGivenInvalidGroupedCreateTemplate()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddHttpTests();
        var scheduler = new RecordingStartupScheduler();
        _ = builder.Services.AddSingleton<IRequestScheduler>(scheduler);
        _ = builder.Services.AddSingleton(TestJson.Catalog(RequestTransportId.Schedule, typeof(FitzHostedRequest)));
        _ = builder.Services.AddPortia()
            .AddRequestSchedule(new FitzHostedRequest(),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.System)
                {
                    RouteValues = new RequestRouteValues("started")
                })
            .AddWorkers();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();
        _ = _app.MapGroup("/tenants/{tenant_id}")
            .MapPortiaPost<CreateTemplateProbe, PortiaCreateOutcome<string>>("/widgets",
                endpoint => endpoint.Created("/tenants/{tenant_id}/widgets/{missing}"));

        // Act
        var exception = await Record.ExceptionAsync(() => _app.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("missing", failure.Message, StringComparison.Ordinal);
        Assert.Empty(scheduler.Requests);
    }

    internal sealed record CreateTemplateProbe(string Name) : IRequest<PortiaCreateOutcome<string>>;

    /// <summary>Root route sources are validated before a Portia startup schedule can run.</summary>
    [Fact]
    public async Task ShouldRejectRouteBeforeStartupScheduleGivenInvalidRootCustomRoute()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddHttpTests();
        var scheduler = new RecordingStartupScheduler();
        _ = builder.Services.AddSingleton<IRequestScheduler>(scheduler);
        _ = builder.Services.AddSingleton(TestJson.Catalog(RequestTransportId.Schedule, typeof(FitzHostedRequest)));
        _ = builder.Services.AddPortia()
            .AddRequestSchedule(new FitzHostedRequest(),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.System)
                {
                    RouteValues = new RequestRouteValues("started")
                })
            .AddWorkers();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();

        // Act
        _ = _app.MapPortiaGet<HttpGetWidget, string>(
            "/tenants/{tenant_id}/widgets/{widget_id}", endpoint => endpoint
                .Parameter<Uuid>("widget_id", PortiaHttpParameterLocation.Route)
                .OnBind(http => new HttpGetWidget(
                    Uuid.Parse((string)http.Request.RouteValues["widget_id"]!, CultureInfo.InvariantCulture))));

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _app.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Custom route parameters must exactly match", error.Message, StringComparison.Ordinal);
        Assert.Empty(scheduler.Requests);
    }

    /// <summary>A valid grouped route releases deferred startup schedules after its complete pattern is validated.</summary>
    [Fact]
    public async Task ShouldRunStartupScheduleGivenValidGroupedRoute()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddHttpTests();
        var scheduler = new RecordingStartupScheduler();
        _ = builder.Services.AddSingleton<IRequestScheduler>(scheduler);
        _ = builder.Services.AddSingleton(TestJson.Catalog(RequestTransportId.Schedule, typeof(FitzHostedRequest)));
        _ = builder.Services.AddPortia()
            .AddRequestSchedule(new FitzHostedRequest(),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.System)
                {
                    RouteValues = new RequestRouteValues("started")
                })
            .AddWorkers();
        _ = builder.Services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _app = builder.Build();
        _ = _app.MapGroup("/tenants/{tenant_id}")
            .MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}", endpoint => endpoint
                .Parameter<string>("tenant_id", PortiaHttpParameterLocation.Route)
                .Parameter<Uuid>("widget_id", PortiaHttpParameterLocation.Route)
                .OnBind(http => new HttpGetWidget(
                    Uuid.Parse((string)http.Request.RouteValues["widget_id"]!, CultureInfo.InvariantCulture))));

        // Act
        await _app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["started"], scheduler.Requests);
    }

    /// <inheritdoc />
    [Fact]
    public async Task ShouldMapToBadRequestGivenCustomJsonBindingFailure()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/custom-json", endpoint =>
            endpoint
                .Accepts<string>("application/json")
                .OnBind(_ => throw new JsonException("truncated"))));

        // Act
        var response = await client.PostAsync("/custom-json",
            new StringContent("{", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    ///     Verifies that a route value failing its type's <c>TryParse</c> convention (an
    ///     unparseable Uuid) is a 400, not an unhandled exception.
    /// </summary>
    [Fact]
    public async Task ShouldReturnBadRequestGivenRouteValueFailsTryParse()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}"));

        // Act
        var response = await client.GetAsync("/widgets/not-a-uuid?include_archived=true", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    ///     Verifies that a nested collection body property (no <c>TryParse</c> convention available)
    ///     binds correctly via the generator's JSON-fallback path.
    /// </summary>
    [Fact]
    public async Task ShouldBindNestedCollectionGivenBodyProperty()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpCreateOrder, Uuid>("/orders"));

        // Act
        var response = await client.PostAsJsonAsync("/orders", new
        {
            lines = new[] { new { sku = "ABC", quantity = 2 } }
        }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var orderId = await response.Content.ReadFromJsonAsync<Uuid>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(Uuid.Empty, orderId);
    }

    /// <summary>
    ///     Regression test: a nested body property whose JSON shape doesn't match its target type
    ///     (a string where an array was expected) must be a 400, not an unhandled 500 — this exact
    ///     case previously threw an uncaught <see cref="JsonException" /> straight through to the
    ///     client, discovered only through a manual HTTP request.
    /// </summary>
    [Fact]
    public async Task ShouldReturnBadRequestGivenNestedBodyPropertyIsMalformed()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpCreateOrder, Uuid>("/orders"));

        // Act
        var response = await client.PostAsync(
            "/orders",
            new StringContent( /*lang=json,strict*/ """{"lines":"not-an-array"}""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    ///     Verifies that malformed top-level JSON (not just a malformed nested property) is a 400.
    /// </summary>
    [Fact]
    public async Task ShouldReturnBadRequestGivenTopLevelBodyIsNotValidJson()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpCreateOrder, Uuid>("/orders"));

        // Act
        var response = await client.PostAsync(
            "/orders",
            new StringContent("{not json at all", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    ///     Verifies that a completely empty body on an endpoint that requires one is a 400, not an
    ///     unhandled exception — an empty stream isn't "malformed JSON" in the same sense as
    ///     truncated or garbled text, so it's worth checking <c>JsonDocument.ParseAsync</c> fails the
    ///     same clean way for it.
    /// </summary>
    [Fact]
    public async Task ShouldReturnBadRequestGivenBodyIsCompletelyEmpty()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpCreateOrder, Uuid>("/orders"));

        // Act
        var response = await client.PostAsync("/orders", new ByteArrayContent([]), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    ///     Verifies the <c>Prefer: respond-async</c> pivot: a request that's also
    ///     the queue capability is enqueued and answered with 202 Accepted instead of dispatched
    ///     synchronously, with no separate "Async"-suffixed endpoint to opt into it.
    /// </summary>
    [Fact]
    public async Task ShouldPivotToQueueGivenPreferRespondAsyncHeaderIsSent()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(
            app => app.MapPortiaPost<HttpSendPing>("/ping"),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/ping")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.Add("Prefer", "respond-async");
        request.Headers.Add("Authorization", "Bearer carried");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("respond-async", response.Headers.GetValues("Preference-Applied").Single());
        using var receipt = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var requestId = receipt.RootElement.GetProperty("request_id").GetString();
        Assert.NotNull(requestId);
        Assert.NotEqual(Uuid.Empty, Uuid.Parse(requestId, CultureInfo.InvariantCulture));
        _ = Assert.Single(publisher.Enqueued);
        _ = Assert.IsType<HttpSendPing>(publisher.Enqueued[0]);
    }

    /// <summary>
    ///     An anonymous caller has no credential a worker could validate again, so its preference is
    ///     declined and the request runs now rather than being accepted and then rejected unseen.
    /// </summary>
    [Fact]
    public async Task ShouldRunAnonymousCallerSynchronouslyGivenRespondAsyncIsPreferred()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpSendPing>("/ping"),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ping") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Prefer", "respond-async");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(response.Headers.Contains("Preference-Applied"));
        Assert.Empty(publisher.Enqueued);
    }

    /// <summary>
    ///     Verifies a result hook keeps a queuable endpoint synchronous: <c>Prefer: respond-async</c>
    ///     is not honored, so the hook runs after the operation instead of a 202 bypassing it.
    /// </summary>
    [Fact]
    public async Task ShouldRunResultHookInsteadOfQueueingGivenRespondAsyncIsPreferred()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpSendPing>("/queued-sign-in", endpoint => endpoint
                .Produces(StatusCodes.Status302Found)
                .OnResult((_, result) => result.IsSuccess ? Results.Redirect("/home") : null)),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/queued-sign-in")
        { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Prefer", "respond-async");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/home", response.Headers.Location?.OriginalString);
        Assert.False(response.Headers.Contains("Preference-Applied"));
        Assert.Empty(publisher.Enqueued);
    }

    /// <summary>Verifies configuring a queuable endpoint without a result hook still honors respond-async.</summary>
    [Fact]
    public async Task ShouldStillQueueConfiguredEndpointWithoutResultHookGivenRespondAsyncIsPreferred()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpSendPing>("/configured-ping", endpoint => endpoint
                .Produces(StatusCodes.Status409Conflict)),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/configured-ping")
        { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Prefer", "respond-async");
        request.Headers.Add("Authorization", "Bearer carried");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        _ = Assert.Single(publisher.Enqueued);
    }

    /// <summary>Verifies a result hook sees an authorization failure even when respond-async is preferred.</summary>
    [Fact]
    public async Task ShouldRunResultHookForForbiddenQueueableRequestGivenRespondAsyncIsPreferred()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpGuardedQueueAction>("/queued-guarded", endpoint =>
                endpoint
                    .OnResult((_, result) => result.IsSuccess ? null : Results.Redirect("/login"))),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/queued-guarded")
        { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Prefer", "respond-async");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/login", response.Headers.Location?.OriginalString);
        Assert.Empty(publisher.Enqueued);
    }

    /// <summary>Preference names are matched as tokens rather than substrings.</summary>
    [Fact]
    public async Task ShouldDispatchSynchronouslyGivenSubstringWhenPreferenceIsNotExact()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpSendPing>("/ping"),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ping") { Content = JsonContent.Create(new { }) };
        _ = request.Headers.TryAddWithoutValidation("Prefer", "x-respond-async");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(publisher.Enqueued);
    }

    /// <summary>An Authorization header on its own does not establish a credential for background work.</summary>
    [Fact]
    public async Task ShouldRejectQueueHandoffGivenBearerHeaderWithoutAuthenticationEvidence()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpSendPing>("/ping"),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ping") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Prefer", "respond-async");
        request.Headers.Add("Authorization", "Bearer unauthenticated-fixture");

        // Act
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(publisher.Enqueued);
    }

    /// <summary>Only a single nonempty Bearer credential can cross the queue boundary.</summary>
    [Fact]
    public async Task ShouldReturnProblemGivenMalformedAuthorizationWhenQueueing()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpSendPing>("/ping"),
            services => services.AddSingleton<IRequestQueuePublisher>(new RecordingRequestQueuePublisher()));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ping") { Content = JsonContent.Create(new { }) };
        _ = request.Headers.TryAddWithoutValidation("Prefer", "respond-async");
        _ = request.Headers.TryAddWithoutValidation("Authorization", "Basic secret");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        Assert.Equal("Bad Request", problem.GetProperty("title").GetString());
        Assert.True(problem.TryGetProperty("detail", out _));
    }

    /// <summary>Optional HTTP whitespace is removed before validating the Bearer credential.</summary>
    [Fact]
    public async Task ShouldAcceptTrimmedCredentialGivenTrailingWhitespaceWhenQueueing()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpSendPing>("/ping"),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ping") { Content = JsonContent.Create(new { }) };
        _ = request.Headers.TryAddWithoutValidation("Prefer", "respond-async");
        _ = request.Headers.TryAddWithoutValidation("Authorization", "Bearer abc ");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("abc", Assert.Single(publisher.ActorTokens));
    }

    /// <summary>An absent optional body binds as an empty object.</summary>
    [Fact]
    public async Task ShouldBindDefaultsGivenAbsentOptionalBodyWhenPosting()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/optional"));

        // Act
        var response = await client.PostAsync("/optional", new ByteArrayContent([]), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("fallback", await response.Content.ReadFromJsonAsync<string>(cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>JSON bodies are rejected before exceeding the configured bound.</summary>
    [Fact]
    public async Task ShouldReturnPayloadTooLargeGivenBodyExceedsConfiguredMaximumWhenPosting()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/optional"),
            services => services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 8));

        // Act
        var response = await client.PostAsync("/optional", new StringContent(
            /*lang=json,strict*/ """{"value":"too-long"}""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>
    ///     Verifies that a body limit misconfigured to zero or below fails every request visibly as a
    ///     500 rather than silently lifting the limit, and that the response discloses nothing about the
    ///     cause — the same non-disclosing shape any unexpected failure at this boundary takes.
    /// </summary>
    /// <param name="maximum">The misconfigured body limit.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ShouldFailVisiblyWithoutDisclosureGivenBodyLimitIsMisconfigured(long maximum)
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/optional"),
            services => services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = maximum));

        // Act
        var response = await client.PostAsync("/optional", new StringContent(
            /*lang=json,strict*/ """{"value":"x"}""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("An unexpected error occurred.", body, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PortiaHttpOptions.MaxJsonBodyBytes), body, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that a client abort is requested cancellation, not a fault: the endpoint aborts the
    ///     connection rather than logging a fault and writing a 500 that nobody can receive.
    /// </summary>
    [Fact]
    public async Task ShouldAbortWithoutFaultGivenClientAbortsUnaryRequest()
    {
        // Arrange
        var logs = new RecordingLoggerProvider();

        // Act
        _ = await StartAsync(app => app.MapPortiaGet<HttpGetWidget, string>("/widgets/{widget_id}"),
            services => services.AddSingleton<ILoggerProvider>(logs));

        // Assert
        var endpoint = Assert.Single(((IEndpointRouteBuilder)_app!).DataSources
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>());
        await using var scope = _app!.Services.CreateAsyncScope();
        var lifetime = new AbortedRequestLifetime();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Request.Method = HttpMethods.Get;
        context.Request.RouteValues["widget_id"] = Uuid.CreateVersion4().ToString();

        await endpoint.RequestDelegate!(context);

        Assert.True(lifetime.Aborted);
        Assert.NotEqual(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.DoesNotContain(logs.Levels, level => level >= LogLevel.Error);
    }

    /// <summary>
    ///     Verifies that a body property whose casing differs from the configured naming policy still
    ///     binds. The generated binder looks for the exact name first and falls back to a case-insensitive
    ///     match, which is what lets a hand-written client that sends <c>Value</c> work against an
    ///     endpoint whose policy produced <c>value</c>.
    /// </summary>
    /// <param name="json">The request body, spelling the property some other way.</param>
    [Theory]
    [InlineData( /*lang=json,strict*/ """{"Value":"bound"}""")]
    [InlineData( /*lang=json,strict*/ """{"VALUE":"bound"}""")]
    public async Task ShouldBindBodyPropertyGivenCasingDifferentFromNamingPolicy(string json)
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpOptionalBody, string>("/optional"));

        // Act
        var response = await client.PostAsync("/optional",
            new StringContent(json, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"bound\"", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Verifies that the same endpoint dispatches synchronously — never touching the queue —
    ///     when the caller doesn't send the <c>Prefer: respond-async</c> header.
    /// </summary>
    [Fact]
    public async Task ShouldDispatchSynchronouslyGivenNoPreferHeader()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(
            app => app.MapPortiaPost<HttpSendPing>("/ping"),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));

        // Act
        var response = await client.PostAsJsonAsync("/ping", new { }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(publisher.Enqueued);
    }

    /// <summary>
    ///     Verifies that <see cref="RequiresPermissionAttribute" /> is enforced through the real HTTP
    ///     pipeline — a caller lacking the permission gets 403, never reaching the handler.
    /// </summary>
    [Fact]
    public async Task ShouldReturnForbiddenGivenCallerLacksRequiredPermission()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpGuardedAction>("/guarded"));

        // Act
        var response = await client.PostAsJsonAsync("/guarded", new { }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("false", response.Headers.GetValues(ResultHttpExtensions.TransientHeaderName).Single());
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("about:blank", problem.RootElement.GetProperty("type").GetString());
        Assert.Equal("Forbidden", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(403, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Contains("http:guarded", problem.RootElement.GetProperty("detail").GetString(),
            StringComparison.Ordinal);
        Assert.Equal("/guarded", problem.RootElement.GetProperty("instance").GetString());
        Assert.False(problem.RootElement.GetProperty("transient").GetBoolean());
        Assert.False(problem.RootElement.TryGetProperty("message", out _));
    }

    /// <summary>A transient request failure remains distinguishable over HTTP.</summary>
    [Fact]
    public async Task ShouldExposeProblemAndHeaderGivenTransientRequestFailure()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Path = "/conflict";
        context.Response.Body = new MemoryStream();
        var result = Result.Failure(new RequestError(RequestErrorKind.Conflict, "Try again.", true));

        // Act
        await result.ToHttpResult().ExecuteAsync(context);

        // Assert
        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        Assert.Equal("true", context.Response.Headers[ResultHttpExtensions.TransientHeaderName].ToString());
        context.Response.Body.Position = 0;
        using var problem = await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(problem.RootElement.GetProperty("transient").GetBoolean());
    }

    /// <summary>Unauthorized failures remain bodyless but advertise their authentication scheme.</summary>
    [Fact]
    public async Task ShouldChallengeBearerWithoutLeakingDetailGivenUnauthorizedCaller()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var result = Result.Failure(new RequestError(RequestErrorKind.Unauthorized, "IDX secret"));

        // Act
        await result.ToHttpResult().ExecuteAsync(context);

        // Assert
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Equal("Bearer", context.Response.Headers.WWWAuthenticate.ToString());
        Assert.Equal("false", context.Response.Headers[ResultHttpExtensions.TransientHeaderName].ToString());
        Assert.Equal(0, context.Response.Body.Length);
    }

    /// <summary>
    ///     Verifies that a caller who does carry the required permission claim reaches the handler.
    /// </summary>
    [Fact]
    public async Task ShouldSucceedGivenCallerHasRequiredPermission()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpGuardedAction>("/guarded"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/guarded")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.Add("X-Debug-Permission", "http:guarded");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>
    ///     Closes the last named, previously-unverified gap: a nested body property whose type is a
    ///     value type (a <c>record struct</c>, no <c>TryParse</c>) rather than a reference type.
    ///     <c>JsonElement.Deserialize&lt;TValue&gt;()</c> returns <c>TValue?</c>, i.e.
    ///     <see cref="Nullable{T}" /> for a value type — this only ever verified working for
    ///     reference-type nested shapes (<see cref="HttpOrderLine" />'s <see cref="List{T}" />)
    ///     before now.
    /// </summary>
    [Fact]
    public async Task ShouldBindValueGivenValueTypeNestedBodyProperty()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaPost<HttpCreatePayment, Uuid>("/payments"));

        // Act
        var response =
            await client.PostAsJsonAsync("/payments", new { amount = new { currency = "USD", cents = 500 } }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var paymentId = await response.Content.ReadFromJsonAsync<Uuid>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(Uuid.Empty, paymentId);
    }

    /// <summary>
    ///     Verifies streaming as an incrementally-flushed JSON array.
    /// </summary>
    [Fact]
    public async Task ShouldStreamAsJsonArrayGivenStreamRequest()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGetStream<HttpListWidgets, string>("/widgets"));

        var response = await client.GetAsync("/widgets", TestContext.Current.CancellationToken);

        // Act
        var items = await response.Content.ReadFromJsonAsync<List<string>>(cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["a", "b"], items);
    }

    /// <summary>A failed stream guard is a problem response, because no JSON array was written yet.</summary>
    [Fact]
    public async Task ShouldReturnGuardProblemBeforeJsonStreamGivenStreamGuardFails()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGetStream<HttpListWidgets, string>("/guarded-widgets"),
            AddConflictStreamGuard);

        // Act
        var response = await client.GetAsync("/guarded-widgets", TestContext.Current.CancellationToken);

        // Assert
        await AssertGuardConflictAsync(response);
    }

    /// <summary>A failed stream guard is a problem response, because no event was written yet.</summary>
    [Fact]
    public async Task ShouldReturnGuardProblemBeforeServerSentEventsGivenStreamGuardFails()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGetSse<HttpListWidgets, string>("/guarded-widget-events"),
            AddConflictStreamGuard);

        // Act
        var response = await client.GetAsync("/guarded-widget-events", TestContext.Current.CancellationToken);

        // Assert
        await AssertGuardConflictAsync(response);
    }

    static void AddConflictStreamGuard(IServiceCollection services) => _ = services
        .AddScoped<ConflictStreamGuard>()
        .AddSingleton<RequestGuardRegistration>(new RequestGuardRegistration<HttpListWidgets, ConflictStreamGuard>());

    static async Task AssertGuardConflictAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("widgets are being rebuilt", problem.RootElement.GetProperty("detail").GetString());
    }

    /// <summary>
    ///     Verifies streaming as Server-Sent Events, driven by the exact same
    ///     <see cref="IStreamRequestHandler{TRequest,TOut}" /> as the JSON-array mapping above.
    /// </summary>
    [Fact]
    public async Task ShouldStreamAsServerSentEventsGivenStreamRequest()
    {
        // Arrange
        var client = await StartAsync(app => app.MapPortiaGetSse<HttpListWidgets, string>("/widgets/events"));

        var response = await client.GetAsync("/widgets/events", TestContext.Current.CancellationToken);

        // Act
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data: a", body, StringComparison.Ordinal);
        Assert.Contains("data: b", body, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that the <c>Prefer: respond-async</c> pivot authorizes before it accepts. The
    ///     queue write is durable and the 202 is final, so a caller who could not run the request
    ///     synchronously must not be able to place it on the queue either — otherwise an
    ///     unauthenticated caller can fill a durable queue with work that only fails much later,
    ///     at the worker, as a dead letter.
    /// </summary>
    [Fact]
    public async Task ShouldReturnForbiddenWithoutEnqueueingGivenCallerLacksPermissionAndPrefersRespondAsync()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpGuardedQueueAction>("/guarded-queue"),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/guarded-queue")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.Add("Prefer", "respond-async");
        request.Headers.Add("Authorization", "Bearer carried");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(publisher.Enqueued);
        Assert.False(response.Headers.Contains("Preference-Applied"));
    }

    /// <summary>
    ///     A caller whose credential could not be carried to a worker is still refused for lacking
    ///     permission first, exactly as without the preference; the credential's shape is checked only
    ///     for a caller who could run the request.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldReturnForbiddenBeforeCheckingTheCredentialGivenPreferringRespondAsync(bool cookieIdentity)
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpGuardedQueueAction>("/guarded-queue"),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/guarded-queue")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.Add("Prefer", "respond-async");

        if (cookieIdentity)
            request.Headers.Add("X-Debug-Permission", "http:other");
        else
            _ = request.Headers.TryAddWithoutValidation("Authorization", "Basic secret");

        // Act

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(publisher.Enqueued);
    }

    /// <summary>
    ///     Verifies the other half of that contract: an authorized caller still pivots to the queue,
    ///     so authorizing before accepting does not cost the asynchronous path.
    /// </summary>
    [Fact]
    public async Task ShouldRejectAsyncCallerGivenAuthenticatedCallerWithoutPortableBearerCredential()
    {
        // Arrange
        var publisher = new RecordingRequestQueuePublisher();
        var client = await StartAsync(app => app.MapPortiaPost<HttpGuardedQueueAction>("/guarded-queue"),
            services => services.AddSingleton<IRequestQueuePublisher>(publisher));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/guarded-queue")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.Add("Prefer", "respond-async");
        request.Headers.Add("X-Debug-Permission", "http:guarded-queue");

        // Act
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(publisher.Enqueued);
    }

    async Task<HttpClient> StartAsync(
        Action<IEndpointRouteBuilder> map,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
        _ = builder.Services.AddSingleton<IPermissionEvaluator, DebugHeaderPermissionEvaluator>();
        configureServices?.Invoke(builder.Services);
        _ = builder.Services.AddHttpTests();

        _app = builder.Build();

        _ = _app.Use(async (context, next) =>
        {
            if (context.Request.Headers.TryGetValue("X-Debug-Permission", out var permission) && permission.Count > 0)
            {
                var identity = new ClaimsIdentity([new Claim("permission", permission[0]!)], "Debug");
                context.User = new ClaimsPrincipal(identity);
            }

            var authorization = context.Request.Headers.Authorization;
            var accepted = authorization.Count == 1 ? authorization[0]?.TrimEnd() switch
            {
                "Bearer carried" => "carried",
                "Bearer abc" => "abc",
                _ => null
            } : null;

            if (accepted is not null)
            {
                if (context.User.Identity?.IsAuthenticated != true)
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, "http-fixture")], "TestBearer"));
                }

                var properties = new AuthenticationProperties();
                properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = accepted }]);
                context.Features.Set<IAuthenticateResultFeature>(new VerifiedBearerFeature
                {
                    AuthenticateResult = AuthenticateResult.Success(new AuthenticationTicket(context.User, properties, "TestBearer"))
                });
            }

            await next(context);
        });

        map(_app);

        await _app.StartAsync();
        return _app.GetTestClient();
    }

    sealed class VerifiedBearerFeature : IAuthenticateResultFeature
    {
        public AuthenticateResult? AuthenticateResult { get; set; }
    }

    sealed class AbortedRequestLifetime : IHttpRequestLifetimeFeature
    {
        public bool Aborted { get; private set; }

        public CancellationToken RequestAborted { get; set; } = new(true);

        public void Abort() => Aborted = true;
    }

    sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<LogLevel> Levels { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Levels.Enqueue(logLevel);

        public void Dispose()
        {
        }
    }

    sealed class DebugHeaderPermissionEvaluator : IPermissionEvaluator
    {
        public ValueTask<Result> EvaluateAsync(
            ClaimsPrincipal actor,
            string permission,
            CancellationToken ct = default
        ) =>
            ValueTask.FromResult(actor.HasClaim("permission", permission)
                ? Result.Success
                : Result.Failure(new RequestError(RequestErrorKind.Forbidden, $"Missing permission '{permission}'.")));
    }

    sealed class RecordingRequestQueuePublisher : IRequestQueuePublisher
    {
        public List<object> Enqueued { get; } = [];
        public List<string?> ActorTokens { get; } = [];
        public List<RequestMetadata> Metadata { get; } = [];

        public ValueTask EnqueueAsync<TRequest>(
            TRequest request,
            RequestQueueOptions? options = null,
            CancellationToken ct = default
        )
            where TRequest : IRequest
        {
            Enqueued.Add(request);
            ActorTokens.Add(options?.ActorToken);
            Metadata.Add(options?.Metadata ?? RequestMetadata.FromRequest(request));
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class ConflictStreamGuard : IRequestGuard<HttpListWidgets>
    {
        public ValueTask<Result> GuardAsync(IRequestContext<HttpListWidgets> context, CancellationToken ct) =>
            ValueTask.FromResult(
                Result.Failure(new RequestError(RequestErrorKind.Conflict, "widgets are being rebuilt")));
    }

    sealed class UnknownLengthContent(byte[] content) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(content).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    sealed class ServerLimitedStream(Stream inner, IHttpMaxRequestBodySizeFeature limit) : Stream
    {
        long _received;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _received;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Receive(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) =>
            Receive(await inner.ReadAsync(buffer, cancellationToken));

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        int Receive(int read)
        {
            _received += read;
            return limit.MaxRequestBodySize is { } maximum && _received > maximum
                ? throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge)
                : read;
        }
    }

    sealed class TestMaxRequestBodySizeFeature(long? maximum, bool readOnly) : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly { get; } = readOnly;
        public long? MaxRequestBodySize { get; set; } = maximum;
    }
}
