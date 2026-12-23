using System.Security.Claims;
using Cntryl.Portia;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;

if (args is ["--stdio", var evidenceDirectory])
{
    await SmokeStdio.RunChildAsync(evidenceDirectory);
    return;
}

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
_ = builder.Services.AddPortia()
    .RequireDependency<SmokeDependency>("native-startup")
    .AddExample("normal", new ReadGreeting("example"), use: PortiaContractUse.Input)
    .AddRequestHandler<ReadGreetingHandler>()
    .AddMcpTool<ReadGreeting>()
    .AddMcpResource<ReadGreeting, string>("greetings://local/{name}",
        values => new ReadGreeting(values["name"]),
        options => { options.Authenticated(); options.AsText("text/plain", value => value); })
    .AddMcpPrompt<ReadGreeting, string>("greeting",
        values => new ReadGreeting(values["name"]),
        value => [new McpPromptMessage("user", value)],
        options => { options.Authenticated(); options.Required("name"); })
    .AddMcpHttp();
var app = builder.Build();
app.Use((context, next) =>
{
    context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, "native-aot-test-actor")], "smoke"));
    return next(context);
});
_ = app.MapPortiaMcp().AllowAnonymous();
await app.StartAsync();

using var http = new HttpClient();
await using var transport = new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = new Uri(new Uri(app.Urls.Single()), "/mcp")
}, http, NullLoggerFactory.Instance, false);
await using var client = await McpClient.CreateAsync(transport);
var tools = await client.ListToolsAsync();
if (!tools.Any(tool => tool.Name == "greetings.read"))
    throw new InvalidOperationException("The packed native MCP server did not expose greetings.read.");
var describedTool = tools.Single(tool => tool.Name == "greetings.read").ProtocolTool;
if (describedTool.Description != "Reads an attributed greeting." ||
    describedTool.InputSchema.GetProperty("properties").GetProperty("name").GetProperty("description").GetString() != "Greeting recipient.")
{
    throw new InvalidOperationException("The packed native MCP tool lost standard Description attributes.");
}

if (describedTool.InputSchema.GetProperty("examples")[0].GetProperty("name").GetString() != "example" ||
    describedTool.InputSchema.GetProperty("properties").GetProperty("name").GetProperty("minLength").GetInt32() != 1)
{
    throw new InvalidOperationException("Native MCP lost shared examples or compiled value constraints.");
}

var invalid = await client.CallToolAsync("greetings.read", new Dictionary<string, object?> { ["name"] = "  " });
if (invalid.IsError != true)
    throw new InvalidOperationException("Native MCP accepted a value rejected by Required.");
var result = await client.CallToolAsync("greetings.read", new Dictionary<string, object?>
{
    ["name"] = "native-aot"
}!);
if (result.IsError == true || result.StructuredContent?.GetProperty("result").GetString() != "Hello, native-aot.")
    throw new InvalidOperationException($"Unexpected MCP result: {result.StructuredContent?.GetRawText()}");
var resource = await client.ReadResourceAsync("greetings://local/native-aot");
if (resource.Contents.Single() is not ModelContextProtocol.Protocol.TextResourceContents resourceText ||
    resourceText.Text != "Hello, native-aot.")
{
    throw new InvalidOperationException("Unexpected MCP resource result.");
}

var prompt = await client.GetPromptAsync("greeting", new Dictionary<string, object?> { ["name"] = "native-aot" });
if (prompt.Messages.Single().Content is not ModelContextProtocol.Protocol.TextContentBlock promptText ||
    promptText.Text != "Hello, native-aot.")
{
    throw new InvalidOperationException("Unexpected MCP prompt result.");
}

await app.StopAsync();
await SmokeStdio.VerifyAsync();

sealed class SmokeDependency : IStartupDependency
{
    public ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct) =>
        ValueTask.FromResult(StartupDependencyStatus.Ready);
}

/// <summary>Reads a greeting without changing application state.</summary>
[System.ComponentModel.Description("Reads an attributed greeting.")]
[Discriminator("greetings.read")]
[RequestRoute("public", "greetings", "message", "read")]
sealed record ReadGreeting([property: System.ComponentModel.Description("Greeting recipient."), System.ComponentModel.DataAnnotations.Required, System.ComponentModel.DataAnnotations.StringLength(64, MinimumLength = 1)] string Name) : IRequest<string>, ICallable, IReadOnlyRequest;

sealed class ReadGreetingHandler : IRequestHandler<ReadGreeting, string>
{
    public ValueTask<Result<string>> HandleAsync(IRequestContext<ReadGreeting> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<string>.Success($"Hello, {context.Request.Name}."));
}
