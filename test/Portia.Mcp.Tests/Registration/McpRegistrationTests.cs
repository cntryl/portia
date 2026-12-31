using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cntryl.Portia.Mcp.TestContracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cntryl.Portia.Tests;

[Collection("MCP HTTP integration")]
public sealed class McpRegistrationTests
{
    [Theory]
    [InlineData("default", false)]
    [InlineData("public", false)]
    [InlineData("authenticated", false)]
    [InlineData("policy", true)]
    public void ShouldDescribeSelectedVisibilityGivenComposedTool(string choice, bool usesPolicy)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddScoped<InspectToolPolicy>();
        _ = services.AddPortia().AddMcpTool<ReadGreeting>(options =>
        {
            _ = choice switch
            {
                "public" => options.Public(),
                "authenticated" => options.Authenticated(),
                "policy" => options.VisibleTo<InspectToolPolicy>(),
                _ => options
            };
        });
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = Assert.Single(provider.GetServices<McpToolRegistration>());

        // Assert
        Assert.Equal(choice, tool.Visibility.ToString(), ignoreCase: true);
        Assert.Equal(usesPolicy ? typeof(InspectToolPolicy) : null, tool.VisibilityPolicyType);
    }

    sealed class InspectToolPolicy : IMcpVisibilityPolicy
    {
        public InspectToolPolicy() => throw new InvalidOperationException("Inspection must not resolve the policy.");
    }

    [Fact]
    public async Task ShouldBindTypedIdentityAndRejectMissingInputGivenMcpTool()
    {
        // Arrange
        var probe = new IdentifiedProbe();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(probe);
        _ = builder.Services.AddPortia().AddRequestHandler<IdentifiedInvocationHandler>()
            .AddMcpTool<IdentifiedInvocation>().AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);
        var id = Uuid.CreateVersion4();
        var arguments = new Dictionary<string, object?> { ["command_id"] = id.ToString() };

        // Act
        var first = await client.CallToolAsync("identities.record", arguments, cancellationToken: TestContext.Current.CancellationToken);
        var retry = await client.CallToolAsync("identities.record", arguments, cancellationToken: TestContext.Current.CancellationToken);
        var missing = await client.CallToolAsync("identities.record", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        var empty = await client.CallToolAsync("identities.record", new Dictionary<string, object?>
        {
            ["command_id"] = Uuid.Empty.ToString(),
        }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.False(first.IsError);
        Assert.False(retry.IsError);
        Assert.True(missing.IsError);
        Assert.True(empty.IsError);
        Assert.Equal("Binding", PortiaFailure(missing).GetProperty("kind").GetString());
        Assert.Equal("Validation", PortiaFailure(empty).GetProperty("kind").GetString());
        Assert.Equal(2, probe.RequestIds.Count);
        Assert.All(probe.RequestIds, actual => Assert.Equal(id, actual));
        Assert.Equal(2, probe.Executions.Distinct().Count());
    }

    [Discriminator("identities.record", 1)]
    public sealed record IdentifiedInvocation(
        [property: JsonPropertyName("command_id")]
        Uuid CommandId)
        : IRequest<string>, ICallable, IIdentifiedRequest
    {
        Uuid IIdentifiedRequest.RequestId => CommandId;
    }

    public sealed class IdentifiedProbe
    {
        public List<Uuid> RequestIds { get; } = [];
        public List<Uuid> Executions { get; } = [];
    }

    public sealed class IdentifiedInvocationHandler(IdentifiedProbe probe)
        : IRequestHandler<IdentifiedInvocation, string>
    {
        public ValueTask<Result<string>> HandleAsync(
            IRequestContext<IdentifiedInvocation> context,
            CancellationToken ct
        )
        {
            probe.RequestIds.Add(context.RequestId);
            probe.Executions.Add(context.ExecutionId);
            return ValueTask.FromResult(Result<string>.Success(context.RequestId.ToString()));
        }
    }

    static readonly int[] NestedInputValues = [2, 3, 5];
    static readonly int[] MalformedInputValues = [1];

    [Fact]
    public void ShouldAddToolGivenExistingApplicationBuilder()
    {
        // Arrange
        var services = new ServiceCollection();
        var application = services.AddPortia().AddRequestHandler<ReadGreetingHandler>();

        // Act
        var returned = application.AddMcpTool<ReadGreeting>(tool => tool.Titled("Read greeting"));

        // Assert
        Assert.Same(application, returned);
        using var provider = services.BuildServiceProvider();
        var tool = Assert.Single(provider.GetServices<McpServerTool>());
        Assert.Equal("greetings.read", tool.ProtocolTool.Name);
        Assert.Equal("Reads a greeting without changing application state.", tool.ProtocolTool.Description);
        Assert.Equal("Read greeting", tool.ProtocolTool.Title);
        Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.True(tool.ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("name", out _));
        Assert.Equal(JsonValueKind.Object, tool.ProtocolTool.OutputSchema?.ValueKind);
        Assert.Equal("object", tool.ProtocolTool.OutputSchema?.GetProperty("type").GetString());
        Assert.Equal("string", tool.ProtocolTool.OutputSchema?.GetProperty("properties")
            .GetProperty("result").GetProperty("type")[0].GetString());
        Assert.Single(provider.GetServices<McpToolRegistration>());
    }

    [Fact]
    public async Task ShouldReturnExplicitFalseHintsGivenAdditiveClosedWorldWrite()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<RejectGreetingHandler>()
            .AddRequestHandler<DocumentedGreetingHandler>()
            .AddMcpTool<RejectGreeting>(tool => tool.NonDestructive().ClosedWorld())
            .AddMcpTool<DocumentedGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                /*lang=json,strict*/ """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
                Encoding.UTF8, "application/json")
        };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");

        // Act
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = Assert.Single(body.Split('\n', StringSplitOptions.RemoveEmptyEntries),
            line => line.StartsWith("data: ", StringComparison.Ordinal));
        using var json = JsonDocument.Parse(data["data: ".Length..]);
        var tools = json.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        var tool = Assert.Single(tools, item => item.GetProperty("name").GetString() == "greetings.reject");
        var annotations = tool.GetProperty("annotations");
        Assert.False(annotations.GetProperty("destructiveHint").GetBoolean());
        Assert.False(annotations.GetProperty("openWorldHint").GetBoolean());
        Assert.False(annotations.TryGetProperty("readOnlyHint", out _));

        var unchanged = Assert.Single(tools, item => item.GetProperty("name").GetString() == "greetings.documented");
        var unchangedAnnotations = unchanged.GetProperty("annotations");
        Assert.False(unchangedAnnotations.TryGetProperty("readOnlyHint", out _));
        Assert.False(unchangedAnnotations.TryGetProperty("destructiveHint", out _));
        Assert.False(unchangedAnnotations.TryGetProperty("idempotentHint", out _));
        Assert.False(unchangedAnnotations.TryGetProperty("openWorldHint", out _));
    }

    [Theory]
    [InlineData("destructive-first")]
    [InlineData("non-destructive-first")]
    [InlineData("open-world-first")]
    [InlineData("closed-world-first")]
    public void ShouldRejectOpposingToolHintsGivenContradictoryDeclarations(string declarations)
    {
        // Arrange
        const string toolName = "greetings.write";
        var application = new ServiceCollection().AddPortia().AddRequestHandler<RejectGreetingHandler>();

        // Act
        var error = Record.Exception(() => application.AddMcpTool<RejectGreeting>(tool =>
        {
            _ = tool.Named(toolName);

            switch (declarations)
            {
                case "destructive-first":
                    _ = tool.Destructive().NonDestructive();
                    break;
                case "non-destructive-first":
                    _ = tool.NonDestructive().Destructive();
                    break;
                case "open-world-first":
                    _ = tool.OpenWorld().ClosedWorld();
                    break;
                case "closed-world-first":
                    _ = tool.ClosedWorld().OpenWorld();
                    break;
            }

        }));

        // Assert
        var invalidOperation = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(toolName, invalidOperation.Message);
        Assert.Contains(declarations.StartsWith("open-world", StringComparison.Ordinal) ||
                        declarations.StartsWith("closed-world", StringComparison.Ordinal)
            ? "open-world"
            : "destructive", invalidOperation.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShouldRejectDestructiveHintGivenReadOnlyRequest()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia().AddRequestHandler<ReadGreetingHandler>();

        // Act
        var error = Record.Exception(() => application.AddMcpTool<ReadGreeting>(tool => tool.Destructive()));

        // Assert
        Assert.Contains(nameof(ReadGreeting), Assert.IsType<InvalidOperationException>(error).Message);
    }

    [Fact]
    public void ShouldUseExplicitDescriptionGivenGeneratedRequestSummary()
    {
        // Arrange
        const string explicitDescription = "Uses the caller-provided description.";
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>(tool => tool.DescribedAs(explicitDescription));

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var tool = Assert.Single(provider.GetServices<McpServerTool>());

        Assert.Equal(explicitDescription, tool.ProtocolTool.Description);
    }

    [Fact]
    public void ShouldGeneratePropertyDescriptionsGivenJsonContractNames()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<DocumentedGreetingHandler>().AddMcpTool<DocumentedGreeting>();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var tool = Assert.Single(provider.GetServices<McpServerTool>());

        Assert.Equal("Reads a greeting by its documented name.", tool.ProtocolTool.Description);
        Assert.Equal("The person whose greeting should be read.", tool.ProtocolTool.InputSchema
            .GetProperty("properties").GetProperty("greeting_name").GetProperty("description").GetString());
    }

    [Fact]
    public void ShouldGeneratePropertyDescriptionsGivenInheritedRequestMembers()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia()
            .AddRequestHandler<InheritedDocumentedGreetingHandler>()
            .AddMcpTool<InheritedDocumentedGreeting>();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var tool = Assert.Single(provider.GetServices<McpServerTool>());

        Assert.Equal("The person whose greeting should be read.", tool.ProtocolTool.InputSchema
            .GetProperty("properties").GetProperty("name").GetProperty("description").GetString());
    }

    [Fact]
    public void ShouldRenderXmlReferencesGivenInheritedDocumentation()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia()
            .AddRequestHandler<MarkupGreetingHandler>()
            .AddRequestHandler<InheritedGreetingHandler>()
            .AddMcpTool<MarkupGreeting>()
            .AddMcpTool<InheritedGreeting>();

        using var provider = services.BuildServiceProvider();

        // Act
        var tools = provider.GetServices<McpServerTool>().ToDictionary(tool => tool.ProtocolTool.Name);

        // Assert
        Assert.Equal("Returns ReadGreeting when the null value is missing; owners use \"Tom & Jerry\".",
            tools["greetings.markup"].ProtocolTool.Description);
        Assert.Equal("Reads a greeting inherited by the concrete MCP request.",
            tools["greetings.inherited"].ProtocolTool.Description);
    }

    [Theory]
    [InlineData("bad/name")]
    [InlineData("not a tool")]
    [InlineData("tøøl")]
    public void ShouldRejectToolNameGivenInvalidName(string name)
    {
        // Arrange
        var application = new ServiceCollection().AddPortia()
            .AddRequestHandler<ReadGreetingHandler>();

        // Act
        var exception = Record.Exception(() =>
            application.AddMcpTool<ReadGreeting>(tool => tool.Named(name)));

        // Assert
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("1 to 128 ASCII", argument.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRejectToolNameGivenMoreThan128Characters()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia()
            .AddRequestHandler<ReadGreetingHandler>();

        // Act
        var exception = Record.Exception(() =>
            application.AddMcpTool<ReadGreeting>(tool => tool.Named(new string('a', 129))));

        // Assert
        Assert.IsType<ArgumentException>(exception);
    }

    [Fact]
    public void ShouldRejectToolGivenInvalidDiscriminatorAsName()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia()
            .AddRequestHandler<InvalidNameGreetingHandler>();

        // Act
        var exception = Record.Exception(() => application.AddMcpTool<InvalidNameGreeting>());

        // Assert
        Assert.IsType<ArgumentException>(exception);
    }

    [Fact]
    public void ShouldRewriteSchemaReferencesGivenResultInsideObjectEnvelope()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia()
            .AddRequestHandler<ReadTreeHandler>()
            .AddMcpTool<ReadTree>();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var schema = Assert.Single(provider.GetServices<McpServerTool>()).ProtocolTool.OutputSchema?.GetRawText();

        Assert.Contains("\"$ref\":\"#/properties/result/", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("\"$ref\":\"#/properties/child", schema, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldGenerateFallbackDescriptionGivenContractsRequestWithoutDocumentation()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia()
            .AddRequestHandler<UndocumentedGreetingHandler>()
            .AddMcpTool<UndocumentedGreeting>();

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var tool = Assert.Single(provider.GetServices<McpServerTool>());

        Assert.Equal("Invokes the UndocumentedGreeting request.", tool.ProtocolTool.Description);
    }

    [Fact]
    public async Task ShouldMapHttpGivenSharedToolDeclarations()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();

        // Act
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints), endpoint =>
            endpoint.DisplayName?.Contains("MCP", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task ShouldDiscoverAndInvokeToolGivenStreamableHttp()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp")
        }, app.GetTestClient(), NullLoggerFactory.Instance);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var result = await client.CallToolAsync("greetings.read", new Dictionary<string, object?>
        {
            ["name"] = "Portia"
        }!, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains(tools, tool => tool.Name == "greetings.read");
        Assert.False(result.IsError, result.StructuredContent?.GetRawText());
        Assert.Equal("Hello, Portia.", result.StructuredContent?.GetProperty("result").GetString());
    }

    /// <summary>
    ///     Streamable HTTP must validate the browser origin; the MCP endpoint applies Portia's cross-origin
    ///     rule, trusting exactly the origins the application's CORS pipeline allows.
    /// </summary>
    [Fact]
    public async Task ShouldRejectRequestGivenCrossOriginUnlessCorsAllowsOrigin()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddCors(options =>
            options.AddPolicy("agents", policy => policy.WithOrigins("https://agent.example")));
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.UseCors("agents");
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();

        // Act
        using var rejected = await client.SendAsync(CrossOriginListTools("https://attacker.example"), TestContext.Current.CancellationToken);
        using var allowed = await client.SendAsync(CrossOriginListTools("https://agent.example"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    /// <summary>
    ///     A page on a DNS-rebound host name is same-origin with the endpoint it reaches, so the cross-origin
    ///     rule accepts it; ASP.NET Core host filtering is what refuses a host the application does not serve.
    /// </summary>
    [Fact]
    public async Task ShouldLeaveDnsRebindingToHostFilteringGivenAspNetCoreAllowedHosts()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["AllowedHosts"] = "localhost";
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();

        // Act
        using var rebound = await client.SendAsync(SameOriginListTools("rebound.example"), TestContext.Current.CancellationToken);
        using var served = await client.SendAsync(SameOriginListTools("localhost"), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, rebound.StatusCode);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
    }

    // What a browser sends from a page served by the host the request reaches.
    static HttpRequestMessage SameOriginListTools(string host)
    {
        var request = BrowserListTools($"http://{host}", "same-origin");
        request.Headers.Host = host;
        return request;
    }

    static HttpRequestMessage CrossOriginListTools(string origin) => BrowserListTools(origin, "cross-site");

    static HttpRequestMessage BrowserListTools(string origin, string fetchSite)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent( /*lang=json,strict*/ """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
                Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("Sec-Fetch-Site", fetchSite);
        request.Headers.Add("Origin", origin);
        return request;
    }

    [Fact]
    public void ShouldRejectDeclarationGivenConflictingToolDeclarations()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>();

        // Act
        var exception = Assert.Throws<InvalidOperationException>(() =>
            application.AddMcpTool<ReadGreeting>(tool => tool.Named("greetings.other")));

        // Assert
        Assert.Contains("conflicting MCP tool declarations", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRejectDuplicateGivenConflictingPropertyDescriptions()
    {
        // Arrange
        var application = new ServiceCollection().AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>(tool => tool.DescribeProperty("Name", "The first description."));

        // Act
        var exception = Record.Exception(() =>
            application.AddMcpTool<ReadGreeting>(tool => tool.DescribeProperty("Name", "The second description.")));

        // Assert
        var invalid = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("conflicting MCP tool declarations", invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRejectTransportActivationGivenNoMcpDeclarations()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>();
        using var app = builder.Build();

        // Act
        var stdio = Record.Exception(() =>
            new ServiceCollection().AddPortia().AddMcpStdio());
        var httpServices = Record.Exception(() =>
            new ServiceCollection().AddPortia().AddMcpHttp());
        var http = Record.Exception(() => app.MapPortiaMcp());

        // Assert
        var stdioException = Assert.IsType<InvalidOperationException>(stdio);
        Assert.Contains("at least one MCP declaration", stdioException.Message, StringComparison.Ordinal);
        var httpServicesException = Assert.IsType<InvalidOperationException>(httpServices);
        Assert.Contains("at least one MCP declaration", httpServicesException.Message, StringComparison.Ordinal);
        var httpException = Assert.IsType<InvalidOperationException>(http);
        Assert.Contains("AddMcpHttp", httpException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRequireExplicitActorPolicyGivenStdioWithoutProviderAndAllowScopedProvider()
    {
        // Arrange
        var missingActor = new ServiceCollection().AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>();
        var services = new ServiceCollection();
        var scoped = services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>();

        // Act
        var exception = Record.Exception(() => missingActor.AddMcpStdio());
        _ = scoped.AddMcpStdio(options => options.UseActorProvider<ScopedActorProvider>());

        // Assert
        var invalid = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("explicit actor policy", invalid.Message, StringComparison.Ordinal);
        var descriptor = Assert.Single(services, service => service.ServiceType == typeof(IMcpActorProvider));
        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
    }

    [Fact]
    public void ShouldApplyBodyLimitGivenPortiaHttpMaxJsonBodyBytes()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.Services.Configure<PortiaHttpOptions>(options => options.MaxJsonBodyBytes = 1_234);
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        using var app = builder.Build();

        // Act
        _ = app.MapPortiaMcp().AllowAnonymous();

        // Assert
        var endpoint = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints),
            candidate => candidate.DisplayName?.Contains("MCP", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Equal(1_234, endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);
        Assert.Null(app.Services.GetService<IHttpContextAccessor>());
    }

    [Fact]
    public void ShouldRejectStatefulHttpGivenStatefulTransportCallback()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp(options => options.Stateless = false);

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var exception = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<HttpServerTransportOptions>>().Value);

        Assert.Contains("requires stateless Streamable HTTP", exception.Message, StringComparison.Ordinal);
        Assert.Contains("cancellation has not been qualified", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldRejectStatefulHttpAtStartupGivenNoMappedEndpoint()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp(options => options.Stateless = false);

        // Act
        await using var app = builder.Build();

        // Assert
        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => app.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("requires stateless Streamable HTTP", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRejectStatefulHttpGivenConfigurationRegisteredAfterPortia()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        builder.Services.Configure<HttpServerTransportOptions>(options =>
            options.SessionMode = HttpServerSessionMode.StatefulForInitializeClients);

        // Act
        using var app = builder.Build();

        // Assert
        var exception = Assert.Throws<OptionsValidationException>(() => app.MapPortiaMcp());

        Assert.Contains("requires stateless Streamable HTTP", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldAllowHttpTransportGivenSafeConfiguration()
    {
        // Arrange
        var services = new ServiceCollection();
        var configured = false;
        _ = services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp(options => options.ConfigureSessionOptions = (_, _, _) =>
            {
                configured = true;
                return Task.CompletedTask;
            });

        using var provider = services.BuildServiceProvider();

        // Act
        var options = provider.GetRequiredService<IOptions<HttpServerTransportOptions>>().Value;

        // Assert
        Assert.True(options.Stateless);
        var sessionOptions = new McpServerOptions();
        await options.ConfigureSessionOptions!(new DefaultHttpContext(), sessionOptions, CancellationToken.None);
        Assert.True(configured);
        Assert.True(sessionOptions.ScopeRequests);
    }

    [Fact]
    public async Task ShouldRejectStartupGivenExposedRequestWithoutHandler()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia().AddMcpTool<ReadGreeting>().AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);

        // Act
        _ = app.MapPortiaMcp().AllowAnonymous();

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("greetings.read", error.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(ReadGreeting).ToString(), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldMapToolFailureGivenExpectedBusinessFailure()
    {
        // Arrange
        var stopped = new ConcurrentQueue<Activity>();
        using var listener = Listen(stopped);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<RejectGreetingHandler>()
            .AddMcpTool<RejectGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp")
        }, app.GetTestClient(), NullLoggerFactory.Instance);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var result = await client.CallToolAsync("greetings.reject", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsError);
        Assert.Equal("Conflict", PortiaFailure(result).GetProperty("kind").GetString());
        Assert.Equal("Greeting already exists.", PortiaFailure(result).GetProperty("message").GetString());
        Assert.True(PortiaFailure(result).GetProperty("isTransient").GetBoolean());
        var receive = Assert.Single(stopped, activity => activity.OperationName == PortiaTelemetry.ProcessActivityName);
        var execute = Assert.Single(stopped, activity => activity.OperationName == PortiaTelemetry.ExecuteActivityName);
        Assert.Equal("conflict", receive.GetTagItem("portia.outcome"));
        Assert.Equal("conflict", execute.GetTagItem("portia.outcome"));
    }

    [Fact]
    public async Task ShouldReportInternalErrorAndRecordFaultGivenPostDispatchJsonException()
    {
        // Arrange
        var probe = new MutationProbe();
        var logs = new CapturingLoggerProvider();
        var stopped = new ConcurrentQueue<Activity>();
        using var listener = Listen(stopped);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton(probe);
        _ = builder.Services.AddPortia()
            .AddRequestHandler<PostDispatchJsonFailureHandler>()
            .AddMcpTool<PostDispatchJsonFailure>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("failures.json", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, probe.Committed);
        Assert.True(result.IsError);
        Assert.Equal("Internal", PortiaFailure(result).GetProperty("kind").GetString());
        Assert.Equal("The tool could not be completed.",
            PortiaFailure(result).GetProperty("message").GetString());
        Assert.DoesNotContain("committed", PortiaFailure(result).GetRawText(), StringComparison.Ordinal);
        var receive = Assert.Single(stopped, activity => activity.OperationName == PortiaTelemetry.ProcessActivityName);
        Assert.Equal(ActivityStatusCode.Error, receive.Status);
        Assert.Equal("fault", receive.GetTagItem("portia.outcome"));
        Assert.Contains(receive.Events, activityEvent => activityEvent.Name == "exception");
        Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Error
                                               && entry.Exception is JsonException);
    }

    [Fact]
    public async Task ShouldNotClassifyAsUnauthorizedGivenUnrelatedActorException()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ArchivedActorFailureHandler>()
            .AddMcpTool<ArchivedActorFailure>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("failures.actor", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsError);
        Assert.Equal("Internal", PortiaFailure(result).GetProperty("kind").GetString());
        Assert.DoesNotContain("Actor 42", PortiaFailure(result).GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldRecordValidationGivenInvalidToolArguments()
    {
        // Arrange
        var stopped = new ConcurrentQueue<Activity>();
        using var listener = Listen(stopped);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("greetings.read", new Dictionary<string, object?>
        {
            ["name"] = 42
        }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsError);
        Assert.Equal("Binding", PortiaFailure(result).GetProperty("kind").GetString());
        var receive = Assert.Single(stopped, activity => activity.OperationName == PortiaTelemetry.ProcessActivityName);
        Assert.Equal("validation", receive.GetTagItem("portia.outcome"));
        Assert.Equal(ActivityStatusCode.Error, receive.Status);
    }

    [Fact]
    public async Task ShouldBindArgumentsGivenNestedObjectArrayScalarAndNullWithRegisteredMetadata()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<InvocationProbe>();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<InspectNestedInputHandler>()
            .AddMcpTool<InspectNestedInput>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("inputs.inspect", new Dictionary<string, object?>
        {
            ["payload"] = new { source_record_id = "single-1", name = "Nested" },
            ["rows"] = new[]
            {
                new { source_record_id = "app-1", name = "Payroll" },
                new { source_record_id = "app-2", name = "Benefits" }
            },
            ["values"] = NestedInputValues,
            ["label"] = "scalar",
            ["note"] = null
        }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsError);
        Assert.Equal("single-1:Nested|app-1:Payroll,app-2:Benefits|2,3,5|scalar|null",
            result.StructuredContent?.GetProperty("result").GetString());
    }

    /// <summary>
    ///     A failing tool that declares an output schema returns no structured content, because the protocol
    ///     requires structured content to conform to that schema; Portia's failure details travel in the result
    ///     metadata instead, where clients read them without validating against the schema.
    /// </summary>
    [Fact]
    public async Task ShouldConformToOutputSchemaGivenFailureOfResultBearingTool()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("greetings.read", new Dictionary<string, object?> { ["name"] = 42 }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsError);
        Assert.Null(result.StructuredContent);
        var failure = PortiaFailure(result);
        Assert.Equal("Binding", failure.GetProperty("kind").GetString());
        Assert.Equal("The tool input is not valid.", failure.GetProperty("message").GetString());
        Assert.False(failure.GetProperty("isTransient").GetBoolean());
        Assert.Equal("The tool input is not valid.",
            Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    static JsonElement PortiaFailure(CallToolResult result) =>
        JsonSerializer.SerializeToElement(result.Meta?["portia/error"]);

    [Fact]
    public async Task ShouldRejectInputBeforeResolvingActorOrInvokingHandlerGivenMalformedNestedInput()
    {
        // Arrange
        var actor = new CountingActorProvider();
        var probe = new InvocationProbe();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IMcpActorProvider>(actor);
        builder.Services.AddSingleton(probe);
        _ = builder.Services.AddPortia()
            .AddRequestHandler<InspectNestedInputHandler>()
            .AddMcpTool<InspectNestedInput>()
            .AddMcpHttp();
        await using var app = builder.Build();
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("inputs.inspect", new Dictionary<string, object?>
        {
            ["payload"] = "not-an-object",
            ["rows"] = new[] { new { source_record_id = "app-1", name = "Payroll" } },
            ["values"] = MalformedInputValues,
            ["label"] = "malformed",
            ["note"] = null
        }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsError);
        Assert.Equal("Binding", PortiaFailure(result).GetProperty("kind").GetString());
        Assert.Equal(0, actor.Invocations);
        Assert.Equal(0, probe.Invocations);
    }

    [Fact]
    public async Task ShouldMapToTransientConflictWithoutRetryGivenCommitConcurrency()
    {
        // Arrange
        var probe = new ConcurrencyProbe();
        var stopped = new ConcurrentQueue<Activity>();
        using var listener = Listen(stopped);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(probe);
        _ = builder.Services.AddPortia()
            .AddRequestHandler<CommitGreetingHandler>()
            .AddMcpTool<CommitGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        var firstCall = client.CallToolAsync("greetings.commit", new Dictionary<string, object?>
        {
            ["expected_version"] = 0
        }, cancellationToken: TestContext.Current.CancellationToken);
        var secondCall = client.CallToolAsync("greetings.commit", new Dictionary<string, object?>
        {
            ["expected_version"] = 0
        }, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var responses = new[] { await firstCall, await secondCall };

        // Assert
        var winner = Assert.Single(responses, result => result.IsError != true);
        var conflict = Assert.Single(responses, result => result.IsError == true);

        Assert.False(winner.IsError);
        Assert.True(conflict.IsError);
        Assert.Equal("Conflict", PortiaFailure(conflict).GetProperty("kind").GetString());
        Assert.Equal("The request conflicted with a concurrent update.",
            PortiaFailure(conflict).GetProperty("message").GetString());
        Assert.True(PortiaFailure(conflict).GetProperty("isTransient").GetBoolean());
        Assert.DoesNotContain("Fitz", PortiaFailure(conflict).GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret/tenant-stream", PortiaFailure(conflict).GetRawText(),
            StringComparison.Ordinal);
        Assert.Equal(2, probe.Attempts);
        Assert.Equal(1, probe.Commits);
        Assert.Equal(2, probe.Validated);
        Assert.Contains(stopped, activity => activity.OperationName == PortiaTelemetry.ProcessActivityName
                                             && Equals(activity.GetTagItem("portia.outcome"), "conflict"));
        Assert.Contains(stopped, activity => activity.OperationName == PortiaTelemetry.ExecuteActivityName
                                             && Equals(activity.GetTagItem("portia.outcome"), "conflict"));
    }

    [Theory]
    [InlineData(true, "CommitOutcomeUnknown")]
    [InlineData(false, "Unavailable")]
    public async Task ShouldExposeDependencyOutcomeWithoutRetryGivenDatabaseFault(bool commitUnknown, string kind)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var probe = new InvocationProbe();
        var database = new GreetingDatabaseFault();
        Exception fault = commitUnknown
            ? new EventStreamCommitUnknownException("secret stream address", database)
            : database;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(probe);
        builder.Services.AddSingleton(fault);
        _ = builder.Services.AddPortia()
            .AddRequestHandler<UnconfirmedGreetingHandler>()
            .AddMcpTool<UnconfirmedGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(ct);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("greetings.unconfirmed", cancellationToken: ct);

        // Assert
        Assert.True(result.IsError);
        Assert.Null(result.StructuredContent);
        var failure = PortiaFailure(result);
        Assert.Equal(kind, failure.GetProperty("kind").GetString());
        Assert.Equal(!commitUnknown, failure.GetProperty("isTransient").GetBoolean());
        Assert.DoesNotContain(database.Message, failure.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret stream address", failure.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret stream address", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text,
            StringComparison.Ordinal);
        Assert.Equal(1, probe.Invocations);
    }

    [Fact]
    public async Task ShouldExposeUnknownCommitGivenDeadlineCancelsCommitReply()
    {
        // Arrange
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        var clock = new ManualTestClock();
        var deadline = TimeSpan.FromHours(1);
        var probe = new CommitReplyProbe();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddSingleton<TimeProvider>(clock);
        _ = builder.Services.AddSingleton(probe);
        _ = builder.Services.AddPortia()
            .AddRequestHandler<InterruptedCommitHandler>()
            .AddMcpTool<InterruptedCommit>()
            .ConfigureMcpLimits(limits => limits.OperationDeadline = deadline)
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(ct);
        await using var client = await HttpClientAsync(app);

        // Act
        var call = client.CallToolAsync("greetings.interrupted-commit", cancellationToken: ct);
        await probe.CommitRequested.Task.WaitAsync(ct);
        clock.Advance(deadline);
        var result = await call;

        // Assert
        Assert.True(result.IsError);
        var failure = PortiaFailure(result);
        Assert.Equal("CommitOutcomeUnknown", failure.GetProperty("kind").GetString());
        Assert.False(failure.GetProperty("isTransient").GetBoolean());
        Assert.DoesNotContain("Private commit failure", failure.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, probe.Invocations);
    }

    [Fact]
    public async Task ShouldUsePortiaActorGivenHttpPrincipal()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadActorHandler>()
            .AddMcpTool<ReadActor>()
            .AddMcpHttp();
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "authenticated-agent")], "test"));
            return next(context);
        });
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp")
        }, app.GetTestClient(), NullLoggerFactory.Instance);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var result = await client.CallToolAsync("actors.read", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("authenticated-agent|mcp|actors.read",
            result.StructuredContent?.GetProperty("result").GetString());
    }

    [Fact]
    public async Task ShouldNotConsultStdioActorProviderGivenAnonymousHttpCaller()
    {
        // Arrange
        var actor = new NamedActorProvider("provider-actor");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IMcpActorProvider>(actor);
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadActorHandler>()
            .AddMcpTool<ReadActor>()
            .AddMcpHttp();
        await using var app = builder.Build();
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("actors.read", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, actor.Invocations);
        Assert.DoesNotContain("provider-actor", PortiaFailure(result).GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectAsBindingGivenMissingOrNullNonNullableArgument(bool explicitNull)
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);
        var arguments = new Dictionary<string, object?>();

        if (explicitNull)
            arguments["name"] = null;

        // Act

        var result = await client.CallToolAsync("greetings.read", arguments, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsError);
        Assert.Equal("Binding", PortiaFailure(result).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task ShouldBindNullGivenOmittedNullableArgument()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<InvocationProbe>();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<InspectNestedInputHandler>()
            .AddMcpTool<InspectNestedInput>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("inputs.inspect", new Dictionary<string, object?>
        {
            ["payload"] = new { source_record_id = "single-1", name = "Nested" },
            ["rows"] = Array.Empty<object>(),
            ["values"] = NestedInputValues,
            ["label"] = "scalar"
        }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsError);
        Assert.Equal("single-1:Nested||2,3,5|scalar|null",
            result.StructuredContent?.GetProperty("result").GetString());
    }

    [Fact]
    public async Task ShouldRequireHttpAuthenticationGivenDefaultConfiguration()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, UnauthenticatedHandler>("test", _ => { });
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        app.UseAuthorization();
        _ = app.MapPortiaMcp();
        await app.StartAsync(TestContext.Current.CancellationToken);

        // Act
        using var http = app.GetTestClient();

        // Assert
        var error = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await McpScenario.ConnectAsync(http, new Uri("http://localhost/mcp"), TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Fact]
    public async Task ShouldComposeWithAuthorizationGivenAspNetAuthorization()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, UnauthenticatedHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        app.UseAuthorization();
        _ = app.MapPortiaMcp().RequireAuthorization();
        await app.StartAsync(TestContext.Current.CancellationToken);

        // Act
        using var http = app.GetTestClient();
        var error = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await McpScenario.ConnectAsync(http, new Uri("http://localhost/mcp"), TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Fact]
    public async Task ShouldDiscoverAndInvokeToolGivenExternalStdioHost()
    {
        // Arrange
        var host = StdioTestHost.AssemblyPath;
        Assert.True(File.Exists(host), $"The stdio test host was not built: {host}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = "dotnet",
            Arguments = [host],
            Name = "Portia stdio integration test",
            ShutdownTimeout = TimeSpan.FromSeconds(5)
        }, NullLoggerFactory.Instance);
        await using var client = await McpClient.CreateAsync(transport, StdioTestHost.CreateClientOptions(),
            cancellationToken: timeout.Token);

        // Act
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        var result = await client.CallToolAsync("stdio.greetings.read", new Dictionary<string, object?>
        {
            ["name"] = "Portia"
        }!, cancellationToken: timeout.Token);

        // Assert
        Assert.Contains(tools, tool => tool.Name == "stdio.greetings.read");
        Assert.Equal("Hello, Portia, from stdio-test-actor.",
            result.StructuredContent?.GetProperty("result").GetString());
    }

    [Fact]
    public async Task ShouldKeepStdoutFreeOfLogLinesGivenStdioProtocol()
    {
        // Arrange
        var host = StdioTestHost.AssemblyPath;
        Assert.True(File.Exists(host), $"The stdio test host was not built: {host}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        process.StartInfo.ArgumentList.Add(host);
        Assert.True(process.Start());
        string? response;
        string? toolsResponse;
        string? callResponse;
        string remainder;

        try
        {
            // Act
            await process.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"strict-test\",\"version\":\"1\"}}}");
            await process.StandardInput.FlushAsync(timeout.Token);
            response = await process.StandardOutput.ReadLineAsync(timeout.Token);

            await process.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\",\"params\":{}}");
            await process.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
            await process.StandardInput.FlushAsync(timeout.Token);
            toolsResponse = await process.StandardOutput.ReadLineAsync(timeout.Token);

            await process.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"stdio.greetings.read\",\"arguments\":{\"name\":\"legacy\"}}}");
            await process.StandardInput.FlushAsync(timeout.Token);
            callResponse = await process.StandardOutput.ReadLineAsync(timeout.Token);

            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            remainder = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(true);
        }

        // Assert

        Assert.False(string.IsNullOrWhiteSpace(response), "The stdio host returned no initialize response.");
        using (JsonDocument.Parse(response))
        {
        }

        Assert.False(string.IsNullOrWhiteSpace(toolsResponse), "The stdio host returned no tools response.");
        using (var toolsDocument = JsonDocument.Parse(toolsResponse))
        {
            var tool = Assert.Single(toolsDocument.RootElement.GetProperty("result").GetProperty("tools")
                .EnumerateArray().ToArray());
            Assert.Equal("object", tool.GetProperty("outputSchema").GetProperty("type").GetString());
        }

        Assert.False(string.IsNullOrWhiteSpace(callResponse), "The stdio host returned no call response.");
        using (var callDocument = JsonDocument.Parse(callResponse))
        {
            Assert.Equal("Hello, legacy, from stdio-test-actor.", callDocument.RootElement
                .GetProperty("result").GetProperty("structuredContent").GetProperty("result").GetString());
        }

        foreach (var line in remainder.Split('\n', StringSplitOptions.RemoveEmptyEntries
                                                   | StringSplitOptions.TrimEntries))
        {
            using (JsonDocument.Parse(line))
            {
            }
        }
    }

    [Fact]
    public async Task ShouldCancelHandlerGivenClientCancellation()
    {
        // Arrange
        var probe = new CancellationProbe();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(probe);
        _ = builder.Services.AddPortia()
            .AddRequestHandler<WaitForCancellationHandler>()
            .AddMcpTool<WaitForCancellation>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp")
        }, app.GetTestClient(), NullLoggerFactory.Instance);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        // A failure bound only; the cancellation under test is the explicit one below.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var call = client.CallToolAsync("cancellation.wait", new Dictionary<string, object?>(),
            cancellationToken: cancellation.Token);
        await probe.Started.Task.WaitAsync(timeout.Token);
        await cancellation.CancelAsync();

        // Assert
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await call);
        await probe.Canceled.Task.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task ShouldCreateFreshBoundedActivitiesGivenReceiveAndExecute()
    {
        // Arrange
        var stopped = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PortiaTelemetry.SourceName,
            Sample = static (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = stopped.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadGreetingHandler>()
            .AddMcpTool<ReadGreeting>()
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app);
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp")
        }, app.GetTestClient(), NullLoggerFactory.Instance);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);

        // Act
        _ = await client.CallToolAsync("greetings.read", new Dictionary<string, object?> { ["name"] = "trace" }, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        var receive = Assert.Single(stopped, activity => activity.OperationName == PortiaTelemetry.ProcessActivityName);
        var execute = Assert.Single(stopped, activity => activity.OperationName == PortiaTelemetry.ExecuteActivityName);
        Assert.Equal(receive.Id, execute.ParentId);
        Assert.Equal("mcp", receive.GetTagItem("portia.transport.name"));
        Assert.Equal("mcp", execute.GetTagItem("portia.transport.name"));
        Assert.DoesNotContain(receive.TagObjects,
            tag => tag.Key.Contains("argument", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ShouldKeyTelemetryByDiscriminatorGivenRenamedTool()
    {
        // Arrange
        var stopped = new ConcurrentQueue<Activity>();
        using var listener = Listen(stopped);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _ = builder.Services.AddPortia()
            .AddRequestHandler<ReadActorHandler>()
            .AddMcpTool<ReadActor>(tool => tool.Named("actors.alias"))
            .AddMcpHttp();
        await using var app = builder.Build();
        UseTestActor(app, "aliased-agent");
        _ = app.MapPortiaMcp().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var client = await HttpClientAsync(app);

        // Act
        var result = await client.CallToolAsync("actors.alias", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("aliased-agent|mcp|actors.alias",
            result.StructuredContent?.GetProperty("result").GetString());
        var receive = Assert.Single(stopped, activity => activity.OperationName == PortiaTelemetry.ProcessActivityName);
        var execute = Assert.Single(stopped, activity => activity.OperationName == PortiaTelemetry.ExecuteActivityName);
        Assert.Equal("actors.read", receive.GetTagItem("portia.request.name"));
        Assert.Equal("actors.read", execute.GetTagItem("portia.request.name"));
    }

    static ActivityListener Listen(ConcurrentQueue<Activity> stopped)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PortiaTelemetry.SourceName,
            Sample = static (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = stopped.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    static async ValueTask<McpClient> HttpClientAsync(WebApplication app)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp")
        }, app.GetTestClient(), NullLoggerFactory.Instance);
        return await McpClient.CreateAsync(transport);
    }

    static void UseTestActor(WebApplication app, string name = "mcp-test-actor") =>
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, name)], "test"));
            return next(context);
        });

    /// <summary>Reads a greeting without changing application state.</summary>
    [Discriminator("greetings.read")]
    [RequestRoute("public", "greetings", "message", "read")]
    public sealed record ReadGreeting(string Name) : IRequest<string>, ICallable, IReadOnlyRequest;

    /// <summary>Reads a greeting by its documented name.</summary>
    /// <param name="Name">The person whose greeting should be read.</param>
    [Discriminator("greetings.documented")]
    public sealed record DocumentedGreeting(
        [property: JsonPropertyName("greeting_name")]
        string Name)
        : IRequest<string>, ICallable;

    public sealed class DocumentedGreetingHandler : IRequestHandler<DocumentedGreeting, string>
    {
        public ValueTask<Result<string>>
            HandleAsync(IRequestContext<DocumentedGreeting> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<string>.Success(context.Request.Name));
    }

    public record DocumentedGreetingBase
    {
        /// <summary>The person whose greeting should be read.</summary>
        public string Name { get; init; } = string.Empty;
    }

    /// <summary>Reads a greeting from an inherited request property.</summary>
    [Discriminator("greetings.inherited-property")]
    public sealed record InheritedDocumentedGreeting : DocumentedGreetingBase, IRequest<string>, ICallable;

    public sealed class InheritedDocumentedGreetingHandler : IRequestHandler<InheritedDocumentedGreeting, string>
    {
        public ValueTask<Result<string>> HandleAsync(
            IRequestContext<InheritedDocumentedGreeting> context,
            CancellationToken ct
        ) => ValueTask.FromResult(Result<string>.Success(context.Request.Name));
    }

    public sealed class ReadGreetingHandler : IRequestHandler<ReadGreeting, string>
    {
        public ValueTask<Result<string>> HandleAsync(IRequestContext<ReadGreeting> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<string>.Success($"Hello, {context.Request.Name}."));
    }

    /// <summary>Always rejects a greeting to freeze the MCP business-error envelope.</summary>
    [Discriminator("greetings.reject")]
    public sealed record RejectGreeting : IRequest, ICallable;

    public sealed class RejectGreetingHandler : IRequestHandler<RejectGreeting>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<RejectGreeting> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Failure(
                new RequestError(RequestErrorKind.Conflict, "Greeting already exists.", true)));
    }

    /// <summary>Inspects structured MCP input.</summary>
    [Discriminator("inputs.inspect")]
    public sealed record InspectNestedInput(
        NestedInput Payload,
        IReadOnlyList<NestedInput> Rows,
        int[] Values,
        string Label,
        string? Note)
        : IRequest<string>, ICallable;

    public sealed record NestedInput(string SourceRecordId, string Name);

    public sealed class InspectNestedInputHandler(InvocationProbe probe)
        : IRequestHandler<InspectNestedInput, string>
    {
        public ValueTask<Result<string>> HandleAsync(
            IRequestContext<InspectNestedInput> context,
            CancellationToken ct
        )
        {
            probe.Invoked();
            return ValueTask.FromResult(Result<string>.Success(
                $"{context.Request.Payload.SourceRecordId}:{context.Request.Payload.Name}|" +
                $"{string.Join(',', context.Request.Rows.Select(row => $"{row.SourceRecordId}:{row.Name}"))}|" +
                $"{string.Join(',', context.Request.Values)}|" +
                $"{context.Request.Label}|{context.Request.Note ?? "null"}"));
        }
    }

    public sealed class InvocationProbe
    {
        int _invocations;
        public int Invocations => Volatile.Read(ref _invocations);
        public void Invoked() => Interlocked.Increment(ref _invocations);
    }

    public sealed class CountingActorProvider : IMcpActorProvider
    {
        int _invocations;
        public int Invocations => Volatile.Read(ref _invocations);

        public ValueTask<ClaimsPrincipal> GetActorAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _invocations);
            return ValueTask.FromResult(new ClaimsPrincipal(new ClaimsIdentity("test")));
        }
    }

    /// <summary>Commits a greeting at an expected version.</summary>
    [Discriminator("greetings.commit")]
    public sealed record CommitGreeting(int ExpectedVersion) : IRequest, ICallable;

    /// <summary>Produces an unconfirmed commit outcome.</summary>
    [Discriminator("greetings.unconfirmed")]
    public sealed record UnconfirmedGreeting : IRequest, ICallable;

    public sealed class UnconfirmedGreetingHandler(InvocationProbe probe, Exception fault) : IRequestHandler<UnconfirmedGreeting>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<UnconfirmedGreeting> context, CancellationToken ct)
        {
            probe.Invoked();
            throw fault;
        }
    }

    [Discriminator("greetings.interrupted-commit")]
    public sealed record InterruptedCommit : IRequest, ICallable;

    public sealed class CommitReplyProbe
    {
        public TaskCompletionSource CommitRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Invocations { get; set; }
    }

    public sealed class InterruptedCommitHandler(CommitReplyProbe probe) : IRequestHandler<InterruptedCommit>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<InterruptedCommit> context, CancellationToken ct)
        {
            probe.Invocations++;
            _ = probe.CommitRequested.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Result.Success;
            }
            catch (OperationCanceledException cancellation) when (ct.IsCancellationRequested)
            {
                var unknown = new EventStreamCommitUnknownException("Private commit failure", cancellation);
                throw new OperationCanceledException(unknown.Message, unknown, ct);
            }
        }
    }

    sealed class GreetingDatabaseFault() : DbException("Private database failure")
    {
        public override bool IsTransient => true;
    }

    public sealed class CommitGreetingHandler(ConcurrencyProbe probe) : IRequestHandler<CommitGreeting>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<CommitGreeting> context, CancellationToken ct)
        {
            if (!await probe.TryCommitAsync(context.Request.ExpectedVersion, ct))
            {
                throw new EventStreamConcurrencyException("Fitz 2001 for secret/tenant-stream");
            }

            return Result.Success;
        }
    }

    public sealed class ConcurrencyProbe
    {
        int _version;
        int _attempts;
        int _commits;
        int _validated;
        readonly TaskCompletionSource _bothValidated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Attempts => Volatile.Read(ref _attempts);
        public int Commits => Volatile.Read(ref _commits);
        public int Validated => Volatile.Read(ref _validated);

        public async ValueTask<bool> TryCommitAsync(int expectedVersion, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);

            if (Volatile.Read(ref _version) != expectedVersion)
                return false;


            if (Interlocked.Increment(ref _validated) == 2)
                _bothValidated.TrySetResult();

            await _bothValidated.Task.WaitAsync(ct);

            if (Interlocked.CompareExchange(ref _version, expectedVersion + 1, expectedVersion) != expectedVersion)
                return false;

            Interlocked.Increment(ref _commits);
            return true;
        }
    }

    /// <summary>Returns the authenticated Portia actor name.</summary>
    [Discriminator("actors.read")]
    [RequestRoute("public", "actors", "actor", "read")]
    public sealed record ReadActor : IRequest<string>, ICallable;

    public sealed class ReadActorHandler : IRequestHandler<ReadActor, string>
    {
        public ValueTask<Result<string>> HandleAsync(IRequestContext<ReadActor> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<string>.Success(
                $"{context.Actor.Identity?.Name ?? "anonymous"}|{context.Invocation.TransportName}|{((McpInvocation)context.Invocation).ToolName}"));
    }

    sealed class UnauthenticatedHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }

    /// <summary>Waits until the MCP client cancels its invocation.</summary>
    [Discriminator("cancellation.wait")]
    public sealed record WaitForCancellation : IRequest, ICallable;

    public sealed class WaitForCancellationHandler(CancellationProbe probe) : IRequestHandler<WaitForCancellation>
    {
        public async ValueTask<Result> HandleAsync(
            IRequestContext<WaitForCancellation> context,
            CancellationToken ct
        )
        {
            probe.Started.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Result.Success;
            }
            catch (OperationCanceledException)
            {
                probe.Canceled.TrySetResult();
                throw;
            }
        }
    }

    public sealed class CancellationProbe
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class ExternalGreetingHandler : IRequestHandler<ExternalGreeting, string>
    {
        public ValueTask<Result<string>> HandleAsync(
            IRequestContext<ExternalGreeting> context,
            CancellationToken ct
        ) => ValueTask.FromResult(Result<string>.Success(context.Request.Name));
    }

    public sealed class UndocumentedGreetingHandler : IRequestHandler<UndocumentedGreeting, string>
    {
        public ValueTask<Result<string>> HandleAsync(
            IRequestContext<UndocumentedGreeting> context,
            CancellationToken ct
        ) => ValueTask.FromResult(Result<string>.Success(context.Request.Name));
    }

    /// <summary>Returns <see cref="ReadGreeting" /> when the <see langword="null" /> value is missing; owners use &quot;Tom &amp; Jerry&quot;.</summary>
    [Discriminator("greetings.markup")]
    public sealed record MarkupGreeting(string Name) : IRequest<string>, ICallable;

    public sealed class MarkupGreetingHandler : IRequestHandler<MarkupGreeting, string>
    {
        public ValueTask<Result<string>> HandleAsync(
            IRequestContext<MarkupGreeting> context,
            CancellationToken ct
        ) => ValueTask.FromResult(Result<string>.Success(context.Request.Name));
    }

    /// <summary>Reads a greeting inherited by the concrete MCP request.</summary>
    public interface IInheritedGreeting;

    /// <inheritdoc />
    [Discriminator("greetings.inherited")]
    public sealed record InheritedGreeting(string Name) : IRequest<string>, ICallable, IInheritedGreeting;

    public sealed class InheritedGreetingHandler : IRequestHandler<InheritedGreeting, string>
    {
        public ValueTask<Result<string>> HandleAsync(
            IRequestContext<InheritedGreeting> context,
            CancellationToken ct
        ) => ValueTask.FromResult(Result<string>.Success(context.Request.Name));
    }

    public sealed class NamedActorProvider(string name) : IMcpActorProvider
    {
        int _invocations;
        public int Invocations => Volatile.Read(ref _invocations);

        public ValueTask<ClaimsPrincipal> GetActorAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _invocations);
            return ValueTask.FromResult(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, name)], "test")));
        }
    }

    public sealed class ScopedActorProvider : IMcpActorProvider
    {
        public ValueTask<ClaimsPrincipal> GetActorAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(new ClaimsPrincipal(new ClaimsIdentity("test")));
    }

    /// <summary>Commits a probe before throwing a JSON exception.</summary>
    [Discriminator("failures.json")]
    public sealed record PostDispatchJsonFailure : IRequest, ICallable;

    public sealed class PostDispatchJsonFailureHandler(MutationProbe probe) : IRequestHandler<PostDispatchJsonFailure>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<PostDispatchJsonFailure> context, CancellationToken ct)
        {
            probe.Committed++;
            throw new JsonException("committed mutation then failed");
        }
    }

    /// <summary>Throws an operation error that happens to mention an actor.</summary>
    [Discriminator("failures.actor")]
    public sealed record ArchivedActorFailure : IRequest, ICallable;

    public sealed class ArchivedActorFailureHandler : IRequestHandler<ArchivedActorFailure>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<ArchivedActorFailure> context, CancellationToken ct) =>
            throw new InvalidOperationException("Actor 42 is archived");
    }

    public sealed class MutationProbe
    {
        public int Committed { get; set; }
    }

    /// <summary>Has a discriminator that is not legal in the MCP tool grammar.</summary>
    [Discriminator("invalid/name")]
    public sealed record InvalidNameGreeting : IRequest, ICallable;

    public sealed class InvalidNameGreetingHandler : IRequestHandler<InvalidNameGreeting>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<InvalidNameGreeting> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    /// <summary>Returns a recursive result schema.</summary>
    [Discriminator("trees.read")]
    public sealed record ReadTree : IRequest<TreeNode>, ICallable;

    public sealed record TreeNode(string Name, TreeNode? Child);

    public sealed class ReadTreeHandler : IRequestHandler<ReadTree, TreeNode>
    {
        public ValueTask<Result<TreeNode>> HandleAsync(IRequestContext<ReadTree> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<TreeNode>.Success(new TreeNode("root", null)));
    }

    sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Entries);

        public void Dispose()
        {
        }

        sealed class CapturingLogger(ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) =>
                entries.Enqueue(new LogEntry(logLevel, exception, formatter(state, exception)));
        }
    }

    sealed record LogEntry(LogLevel Level, Exception? Exception, string Message);
}

