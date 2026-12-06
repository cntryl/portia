using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cntryl.Portia;

static class McpPrimitiveHandlers
{
    internal static void Attach(IMcpServerBuilder server, IServiceCollection services)
    {
        // Filters wrap the SDK's tool handlers, so a hidden tool is neither listed nor callable. They are attached
        // unconditionally because tools may be declared after the transport and must never bypass visibility.
        _ = server.WithRequestFilters(filters => filters
            .AddListToolsFilter(next => async (call, ct) => await FilterToolsAsync(call, next, ct).ConfigureAwait(false))
            .AddCallToolFilter(next => async (call, ct) => await GuardToolCallAsync(call, next, ct)
                .ConfigureAwait(false)));

        if (services.Any(service => service.ServiceType == typeof(McpResourceEntry)))
        {
            _ = server.WithListResourcesHandler(ListResourcesAsync)
                .WithListResourceTemplatesHandler(ListTemplatesAsync)
                .WithReadResourceHandler(ReadResourceAsync);
        }


        if (services.Any(service => service.ServiceType == typeof(McpPromptEntry)))
        {
            _ = server.WithListPromptsHandler(ListPromptsAsync).WithGetPromptHandler(GetPromptAsync);
        }
    }

    internal static void MarkTransportActivated(IServiceCollection services, string transport) =>
        services.AddSingleton(new TransportActivation(transport));

    internal static void RequireDeclarationsBeforeTransport(IServiceCollection services)
    {
        var activation = services.FirstOrDefault(service => service.ServiceType == typeof(TransportActivation))
            ?.ImplementationInstance as TransportActivation;

        if (activation is not null)
        {
            throw new InvalidOperationException(
                $"MCP resources and prompts must be declared before {activation.Transport}().");
        }
    }

    sealed record TransportActivation(string Transport);

    static async ValueTask<ListToolsResult> FilterToolsAsync(
        ModelContextProtocol.Server.RequestContext<ListToolsRequestParams> call,
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next,
        CancellationToken ct
    )
    {
        var result = await next(call, ct).ConfigureAwait(false);
        var services = Services(call);
        var registrations = services.GetServices<McpToolRegistration>().ToDictionary(
            registration => registration.Name, StringComparer.Ordinal);

        if (registrations.Values.All(registration => registration.Access == McpVisibilityKind.Public))
        {
            return result;
        }

        using var timeout = services.GetRequiredService<McpLimits>().StartOperationTimeout(services);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var actor = await ActorAsync(call, deadline.Token).ConfigureAwait(false);
        var visible = new List<Tool>(result.Tools.Count);

        foreach (var tool in result.Tools)
        {
            if (!registrations.TryGetValue(tool.Name, out var registration)
                || registration.Access == McpVisibilityKind.Public
                || await registration.VisibleAsync(services, actor, deadline.Token).ConfigureAwait(false))
            {
                visible.Add(tool);
            }
        }

        result.Tools = visible;
        return result;
    }

    static async ValueTask<CallToolResult> GuardToolCallAsync(
        ModelContextProtocol.Server.RequestContext<CallToolRequestParams> call,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        CancellationToken ct
    )
    {
        var services = Services(call);
        var registration = services.GetServices<McpToolRegistration>()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, call.Params?.Name, StringComparison.Ordinal));

        if (registration is null || registration.Access == McpVisibilityKind.Public)
            return await next(call, ct).ConfigureAwait(false);

        using var timeout = services.GetRequiredService<McpLimits>().StartOperationTimeout(services);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        bool visible;

        try
        {
            var actor = await ActorAsync(call, deadline.Token).ConfigureAwait(false);
            visible = await registration.VisibleAsync(services, actor, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            visible = false;
        }

        // A hidden tool fails exactly as the SDK fails an unknown name, so a caller cannot tell them apart.

        return visible
            ? await next(call, ct).ConfigureAwait(false)
            : throw new McpProtocolException($"Unknown tool: '{call.Params!.Name}'", McpErrorCode.InvalidParams);
    }

    static async ValueTask<ListResourcesResult> ListResourcesAsync(
        ModelContextProtocol.Server.RequestContext<ListResourcesRequestParams> call,
        CancellationToken ct
    )
    {
        var services = Services(call);
        using var timeout = services.GetRequiredService<McpLimits>().StartOperationTimeout(services);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var actor = await ActorAsync(call, deadline.Token).ConfigureAwait(false);
        var visible = new List<Resource>();

        foreach (var entry in services.GetRequiredService<McpPrimitiveCatalog>().FixedResourcesInOrder)
        {
            if (await entry.VisibleAsync(services, actor, deadline.Token).ConfigureAwait(false))
            {
                visible.Add(new Resource
                {
                    Name = entry.Name,
                    Uri = entry.Template,
                    MimeType = entry.MimeType,
                    Title = entry.Options.Title,
                    Description = entry.Options.Description
                });
            }
        }

        return new ListResourcesResult
        {
            Resources = visible,
            TimeToLive = TimeSpan.Zero,
            CacheScope = CacheScope.Private
        };
    }

    static async ValueTask<ListResourceTemplatesResult> ListTemplatesAsync(
        ModelContextProtocol.Server.RequestContext<ListResourceTemplatesRequestParams> call,
        CancellationToken ct
    )
    {
        var services = Services(call);
        using var timeout = services.GetRequiredService<McpLimits>().StartOperationTimeout(services);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var actor = await ActorAsync(call, deadline.Token).ConfigureAwait(false);
        var visible = new List<ResourceTemplate>();

        foreach (var entry in services.GetRequiredService<McpPrimitiveCatalog>().ResourceTemplates)
        {
            if (await entry.VisibleAsync(services, actor, deadline.Token).ConfigureAwait(false))
            {
                visible.Add(new ResourceTemplate
                {
                    Name = entry.Name,
                    UriTemplate = entry.Template,
                    MimeType = entry.MimeType,
                    Title = entry.Options.Title,
                    Description = entry.Options.Description
                });
            }
        }

        return new ListResourceTemplatesResult
        {
            ResourceTemplates = visible,
            TimeToLive = TimeSpan.Zero,
            CacheScope = CacheScope.Private
        };
    }

    static async ValueTask<ReadResourceResult> ReadResourceAsync(
        ModelContextProtocol.Server.RequestContext<ReadResourceRequestParams> call,
        CancellationToken ct
    )
    {
        var services = Services(call);
        var limits = services.GetRequiredService<McpLimits>();
        var uri = call.Params.Uri;
        var validUri = uri is not null && Encoding.UTF8.GetByteCount(uri) <= limits.MaxResourceUriBytes
                                       && McpUri.TryValidate(uri);
        var catalog = services.GetRequiredService<McpPrimitiveCatalog>();
        McpResourceEntry? entry = null;
        Dictionary<string, string>? values = null;

        if (validUri)
        {
            if (catalog.FixedResourcesByUri.TryGetValue(uri!, out var fixedEntry))
            {
                entry = fixedEntry;
                values = [with(StringComparer.Ordinal)];
            }
            else
            {
                var candidateSegments = uri!.Split('/');

                foreach (var candidate in catalog.ResourceTemplates)
                {
                    if (!candidate.MatchValidatedSegments(candidateSegments, out var matched))
                        continue;

                    entry = candidate;
                    values = matched;
                    break;
                }
            }
        }


        using var receive = PortiaTelemetry.StartProcess(entry?.Template ?? "unknown",
            new McpResourceInvocation(entry?.Template ?? "unknown"), PortiaTelemetry.CaptureTraceContext(),
            receivedTraceContext: false);
        using var timeout = limits.StartOperationTimeout(services);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            if (entry is null || values is null)
            {
                throw new McpRequestFailureException(
                    new RequestError(RequestErrorKind.Validation, "Resource unavailable."));
            }

            var actor = await ActorAsync(call, deadline.Token).ConfigureAwait(false);

            if (!await entry.VisibleAsync(services, actor, deadline.Token).ConfigureAwait(false))
            {
                throw new McpRequestFailureException(
                    new RequestError(RequestErrorKind.Validation, "Resource unavailable."));
            }

            var json = services.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
            var result = await entry.ReadAsync(values, uri!, services, actor, json, deadline.Token)
                .ConfigureAwait(false);
            var size = result.Contents.Sum(content => content switch
            {
                TextResourceContents text => JsonEncodedText.Encode(text.Text).EncodedUtf8Bytes.Length
                                             + Encoding.UTF8.GetByteCount(text.Uri) + 128L,
                BlobResourceContents blob => ((long)blob.DecodedData.Length + 2) / 3 * 4
                                             + Encoding.UTF8.GetByteCount(blob.Uri) + 128,
                _ => long.MaxValue
            });

            if (size > limits.MaxResultBytes)
            {
                throw new McpRequestFailureException(
                    new RequestError(RequestErrorKind.Validation, "Resource unavailable."));
            }

            PortiaTelemetry.RecordOutcome(receive, true, null);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            PortiaTelemetry.RecordCanceled(receive);
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            PortiaTelemetry.RecordOutcome(receive, false, null);
            throw new McpException("Resource unavailable.");
        }
        catch (McpActorRequiredException)
        {
            PortiaTelemetry.RecordOutcome(receive, false,
                new RequestError(RequestErrorKind.Unauthorized, "An authenticated actor is required."));
            throw new McpException("Resource unavailable.");
        }
        catch (McpRequestFailureException exception)
        {
            PortiaTelemetry.RecordOutcome(receive, false, exception.Error);
            throw new McpException("Resource unavailable.");
        }
        catch (EventStreamConcurrencyException)
        {
            PortiaTelemetry.RecordOutcome(receive, false,
                new RequestError(RequestErrorKind.Conflict, "The request conflicted with a concurrent update.", true));
            throw new McpException("Resource unavailable.");
        }
        catch (Exception exception)
        {
            PortiaTelemetry.RecordOutcome(receive, false, null);
            PortiaTelemetry.RecordRunnerFault(nameof(McpPrimitiveHandlers), RunnerFaultStage.Execution, exception,
                services.GetService<ILoggerFactory>()?.CreateLogger("Cntryl.Portia.McpPrimitiveHandlers"));
            throw new McpException("Resource unavailable.");
        }
    }

    static async ValueTask<ListPromptsResult> ListPromptsAsync(
        ModelContextProtocol.Server.RequestContext<ListPromptsRequestParams> call,
        CancellationToken ct
    )
    {
        var services = Services(call);
        using var timeout = services.GetRequiredService<McpLimits>().StartOperationTimeout(services);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var actor = await ActorAsync(call, deadline.Token).ConfigureAwait(false);
        var visible = new List<Prompt>();

        foreach (var entry in services.GetRequiredService<McpPrimitiveCatalog>().Prompts)
        {
            if (await entry.VisibleAsync(services, actor, deadline.Token).ConfigureAwait(false))
            {
                visible.Add(new Prompt
                {
                    Name = entry.Name,
                    Title = entry.Title,
                    Description = entry.Description,
                    Arguments = entry.PromptOptions.Arguments
                        .Select(argument => new PromptArgument
                        {
                            Name = argument.Key,
                            Required = argument.Value,
                            Description = entry.PromptOptions.ArgumentDescriptions[argument.Key]
                        }).ToArray()
                });
            }
        }

        return new ListPromptsResult
        {
            Prompts = visible,
            TimeToLive = TimeSpan.Zero,
            CacheScope = CacheScope.Private
        };
    }

    static async ValueTask<GetPromptResult> GetPromptAsync(
        ModelContextProtocol.Server.RequestContext<GetPromptRequestParams> call,
        CancellationToken ct
    )
    {
        var services = Services(call);
        var limits = services.GetRequiredService<McpLimits>();
        var catalog = services.GetRequiredService<McpPrimitiveCatalog>();
        var entry = call.Params.Name is { } name && catalog.PromptsByName.TryGetValue(name, out var found)
            ? found
            : null;
        using var receive = PortiaTelemetry.StartProcess(entry?.Name ?? "unknown",
            new McpPromptInvocation(entry?.Name ?? "unknown"), PortiaTelemetry.CaptureTraceContext(),
            receivedTraceContext: false);
        using var timeout = limits.StartOperationTimeout(services);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            if (entry is null)
            {
                throw new McpRequestFailureException(
                    new RequestError(RequestErrorKind.Validation, "Prompt unavailable."));
            }

            var actor = await ActorAsync(call, deadline.Token).ConfigureAwait(false);

            if (!await entry.VisibleAsync(services, actor, deadline.Token).ConfigureAwait(false))
            {
                throw new McpRequestFailureException(
                    new RequestError(RequestErrorKind.Validation, "Prompt unavailable."));
            }

            var input = call.Params.Arguments ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);

            if (input.Any(argument => !entry.PromptOptions.Arguments.ContainsKey(argument.Key)) ||
                entry.PromptOptions.Arguments.Any(argument => argument.Value && !input.ContainsKey(argument.Key)))
            {
                throw new McpRequestFailureException(
                    new RequestError(RequestErrorKind.Validation, "Prompt unavailable."));
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            long bytes = 0;

            foreach (var argument in input)
            {
                if (argument.Value.ValueKind != JsonValueKind.String)
                {
                    throw new McpRequestFailureException(
                        new RequestError(RequestErrorKind.Validation, "Prompt unavailable."));
                }

                var value = argument.Value.GetString()!;
                bytes += Encoding.UTF8.GetByteCount(argument.Key)
                         + Encoding.UTF8.GetByteCount(argument.Value.GetRawText()) + 4;

                if (bytes > limits.MaxPromptArgumentBytes)
                {
                    throw new McpRequestFailureException(
                        new RequestError(RequestErrorKind.Validation, "Prompt unavailable."));
                }

                values.Add(argument.Key, value);
            }


            var result = await entry.GetAsync(values, services, actor, deadline.Token).ConfigureAwait(false);
            var size = result.Messages.Sum(message => message.Content is TextContentBlock text
                ? JsonEncodedText.Encode(text.Text).EncodedUtf8Bytes.Length + 128L
                : long.MaxValue);

            if (size > limits.MaxResultBytes)
            {
                throw new McpRequestFailureException(
                    new RequestError(RequestErrorKind.Validation, "Prompt unavailable."));
            }

            PortiaTelemetry.RecordOutcome(receive, true, null);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            PortiaTelemetry.RecordCanceled(receive);
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            PortiaTelemetry.RecordOutcome(receive, false, null);
            throw new McpException("Prompt unavailable.");
        }
        catch (McpActorRequiredException)
        {
            PortiaTelemetry.RecordOutcome(receive, false,
                new RequestError(RequestErrorKind.Unauthorized, "An authenticated actor is required."));
            throw new McpException("Prompt unavailable.");
        }
        catch (McpRequestFailureException exception)
        {
            PortiaTelemetry.RecordOutcome(receive, false, exception.Error);
            throw new McpException("Prompt unavailable.");
        }
        catch (EventStreamConcurrencyException)
        {
            PortiaTelemetry.RecordOutcome(receive, false,
                new RequestError(RequestErrorKind.Conflict, "The request conflicted with a concurrent update.", true));
            throw new McpException("Prompt unavailable.");
        }
        catch (Exception exception)
        {
            PortiaTelemetry.RecordOutcome(receive, false, null);
            PortiaTelemetry.RecordRunnerFault(nameof(McpPrimitiveHandlers), RunnerFaultStage.Execution, exception,
                services.GetService<ILoggerFactory>()?.CreateLogger("Cntryl.Portia.McpPrimitiveHandlers"));
            throw new McpException("Prompt unavailable.");
        }
    }

    static IServiceProvider Services(MessageContext call) =>
        call.Services ?? throw new InvalidOperationException("The MCP request has no service scope.");

    internal static async ValueTask<ClaimsPrincipal> ActorAsync(MessageContext call, CancellationToken ct)
    {
        if (call.User is not null)
            return call.User;


        if (PortiaMcpHttpMarker.IsCurrentRequest)
            return new ClaimsPrincipal(new ClaimsIdentity());

        var provider = Services(call).GetService<IMcpActorProvider>()
                       ?? throw new McpActorRequiredException("MCP ingress has no actor provider.");
        return await provider.GetActorAsync(ct).ConfigureAwait(false)
               ?? throw new McpActorRequiredException("MCP ingress has no actor.");
    }
}
