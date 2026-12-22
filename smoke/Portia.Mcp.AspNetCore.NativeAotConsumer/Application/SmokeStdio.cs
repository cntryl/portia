using System.Collections.Concurrent;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using Cntryl.Portia;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

static class SmokeStdio
{
    internal const string ReadyMessage = "Native MCP stdio host starting";
    internal const string ActorName = "native-stdio-actor";
    internal const string ToolName = "native.stdio.read";
    internal const string Started = "started";
    internal const string Canceled = "canceled";
    internal const string Disposed = "disposed";

    internal static async Task RunChildAsync(string evidenceDirectory)
    {
        var builder = Host.CreateApplicationBuilder([]);
        _ = builder.Services.AddSingleton(new SmokeStdioEvidence(evidenceDirectory));
        _ = builder.Services.AddPortia()
            .AddRequestHandler<SmokeStdioGreetingHandler>()
            .AddRequestAuthorizer<SmokeStdioGreetingAuthorizer>()
            .AddMcpTool<SmokeStdioGreeting>()
            .AddMcpResource<SmokeStdioGreeting, string>("greetings://native-stdio/{name}",
                values => new SmokeStdioGreeting(values["name"]),
                options => { options.Authenticated(); options.AsText("text/plain", value => value); })
            .AddMcpPrompt<SmokeStdioGreeting, string>("native-stdio-greeting",
                values => new SmokeStdioGreeting(values["name"]),
                value => [new McpPromptMessage("user", value)],
                options => { options.Authenticated(); options.Required("name"); })
            .AddMcpStdio(options => options.UseActorProvider<SmokeStdioActor>());

        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NativeMcpStdioSmoke");
        LoggerMessage.Define(LogLevel.Information, new EventId(1), ReadyMessage)(logger, null);
        await host.RunAsync();
    }

    internal static async Task VerifyAsync()
    {
        // Arrange
        var stderr = new ConcurrentQueue<string>();
        var stdout = new SmokeStdioProtocolLog();
        using var logs = LoggerFactory.Create(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(stdout));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();

        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { } dotnetRoot)
            environment["DOTNET_ROOT"] = dotnetRoot;

        var evidence = Directory.CreateTempSubdirectory("portia-native-stdio-");

        try
        {
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = Environment.ProcessPath ?? throw new InvalidOperationException("Missing NativeAOT executable path."),
                Arguments = ["--stdio", evidence.FullName],
                InheritEnvironmentVariables = false,
                EnvironmentVariables = environment,
                ShutdownTimeout = TimeSpan.FromSeconds(5),
                StandardErrorLines = stderr.Enqueue
            }, logs);

            Task<ClientCompletionDetails> completion;
            await using (var client = await McpClient.CreateAsync(transport,
                             new McpClientOptions { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan }, logs, ct))
            {
                completion = client.Completion;
                await VerifyPrimitivesAsync(client, ct);

                using var invocation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pending = client.CallToolAsync(ToolName, Arguments("wait"), cancellationToken: invocation.Token);
                await WaitForAsync(evidence, Started, ct);

                // Act
                await invocation.CancelAsync();

                // Assert
                try
                {
                    _ = await pending;
                    throw new InvalidOperationException("The NativeAOT stdio client completed the canceled invocation.");
                }
                catch (OperationCanceledException) when (invocation.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                }

                await WaitForAsync(evidence, Canceled, ct);
                await WaitForAsync(evidence, Disposed, ct);
            }

            var closed = await completion.WaitAsync(ct);

            if (closed is not StdioClientCompletionDetails { ProcessId: > 0, ExitCode: 0, Exception: null } child ||
                child.ProcessId == Environment.ProcessId)
            {
                throw new InvalidOperationException($"The NativeAOT stdio child did not exit cleanly: {closed}.", closed.Exception);
            }

            if (stdout.InvalidFrames != 0)
                throw new InvalidOperationException("The NativeAOT stdio child wrote non-protocol frames to stdout.");

            if (!stderr.Any(line => line.Contains(ReadyMessage, StringComparison.Ordinal)) ||
                stderr.Any(line => line.TrimStart().StartsWith('{') && line.Contains("\"jsonrpc\"", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("The NativeAOT stdio child did not keep diagnostics and protocol frames on their respective streams.");
            }
        }
        finally
        {
            evidence.Delete(recursive: true);
        }
    }

    static async Task VerifyPrimitivesAsync(McpClient client, CancellationToken ct)
    {
        var expected = $"Hello, native, from {ActorName}.";
        var tool = await client.CallToolAsync(ToolName, Arguments("native"), cancellationToken: ct);

        if (tool.IsError == true || tool.StructuredContent?.GetProperty("result").GetString() != expected)
            throw new InvalidOperationException("The NativeAOT stdio tool lost the result or actor identity.");

        var resource = await client.ReadResourceAsync("greetings://native-stdio/native", cancellationToken: ct);

        if (resource.Contents.Single() is not ModelContextProtocol.Protocol.TextResourceContents resourceText || resourceText.Text != expected)
            throw new InvalidOperationException("The NativeAOT stdio resource lost the result or actor identity.");

        var prompt = await client.GetPromptAsync("native-stdio-greeting", Arguments("native"), cancellationToken: ct);

        if (prompt.Messages.Single().Content is not ModelContextProtocol.Protocol.TextContentBlock promptText || promptText.Text != expected)
            throw new InvalidOperationException("The NativeAOT stdio prompt lost the result or actor identity.");

        var denied = await client.CallToolAsync(ToolName, Arguments("denied"), cancellationToken: ct);

        if (denied.IsError != true || denied.Meta?["portia/error"]?["kind"]?.GetValue<string>() != "Forbidden" ||
            denied.Content.Single() is not ModelContextProtocol.Protocol.TextContentBlock { Text: "Greeting access denied." })
        {
            throw new InvalidOperationException("The NativeAOT stdio tool did not return the configured authorization refusal.");
        }
    }

    static Dictionary<string, object?> Arguments(string name) => new() { ["name"] = name };

    static async Task WaitForAsync(DirectoryInfo evidence, string marker, CancellationToken ct)
    {
        try
        {
            while (!File.Exists(Path.Combine(evidence.FullName, marker)))
                await Task.Delay(20, ct);

            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException failure) when (ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"The NativeAOT stdio child did not report '{marker}' before the deadline.", failure);
        }
    }

    sealed class SmokeStdioProtocolLog : ILoggerProvider, ILogger
    {
        int _invalidFrames;

        internal int InvalidFrames => Volatile.Read(ref _invalidFrames);

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (exception is JsonException || eventId.Name is
                "LogTransportMessageParseFailed" or "LogTransportMessageParseFailedSensitive" or "LogTransportMessageParseUnexpectedTypeSensitive")
            {
                Interlocked.Increment(ref _invalidFrames);
            }
        }

        public void Dispose()
        {
        }
    }
}

sealed record SmokeStdioEvidence(string DirectoryPath)
{
    internal void Record(string marker) => File.WriteAllText(Path.Combine(DirectoryPath, marker), marker);
}

[Discriminator(SmokeStdio.ToolName)]
[RequestRoute("smoke", "mcp", "stdio-greeting", "read")]
sealed record SmokeStdioGreeting(string Name) : IRequest<string>, ICallable, IReadOnlyRequest;

sealed class SmokeStdioActor : IMcpActorProvider
{
    public ValueTask<ClaimsPrincipal> GetActorAsync(CancellationToken ct = default) =>
        ValueTask.FromResult(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, SmokeStdio.ActorName)], "smoke")));
}

sealed class SmokeStdioGreetingAuthorizer : IRequestAuthorizer<SmokeStdioGreeting>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<SmokeStdioGreeting> context, CancellationToken ct) =>
        ValueTask.FromResult(context.Actor.Identity?.Name == SmokeStdio.ActorName && context.Request.Name != "denied"
            ? Result.Success
            : Result.Failure(RequestError.Forbidden("Greeting access denied.")));
}

sealed class SmokeStdioGreetingHandler(SmokeStdioEvidence evidence) : IRequestHandler<SmokeStdioGreeting, string>, IDisposable
{
    bool _waiting;

    public async ValueTask<Result<string>> HandleAsync(IRequestContext<SmokeStdioGreeting> context, CancellationToken ct)
    {
        if (context.Request.Name != "wait")
            return Result<string>.Success($"Hello, {context.Request.Name}, from {context.Actor.Identity?.Name}.");

        _waiting = true;
        evidence.Record(SmokeStdio.Started);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The stdio wait completed without cancellation.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            evidence.Record(SmokeStdio.Canceled);
            throw;
        }
    }

    public void Dispose()
    {
        if (_waiting)
            evidence.Record(SmokeStdio.Disposed);
    }
}
