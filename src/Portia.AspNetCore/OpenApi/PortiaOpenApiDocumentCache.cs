using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Cntryl.Portia;

/// <summary>Renders and validates the declared documents on first use, then serves their cached bytes.</summary>
sealed class PortiaOpenApiDocumentCache(IServiceProvider services, IOptions<PortiaHttpOptions> options) : IDisposable
{
    const string JsonContentType = "application/json; charset=utf-8";
    const string YamlContentType = "text/plain+yaml; charset=utf-8";

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly ConcurrentDictionary<string, RenderedDocument> _rendered = new(StringComparer.Ordinal);

    internal IReadOnlyList<string> DocumentNames { get; } = [.. options.Value.OpenApi.DocumentNames.Order(StringComparer.Ordinal)];

    public void Dispose() => _gate.Dispose();

    internal async Task WriteAsync(HttpContext context, string documentName, bool yaml)
    {
        var rendered = await GetAsync(documentName, context.RequestAborted).ConfigureAwait(false);
        var payload = yaml ? rendered.Yaml : rendered.Json;
        context.Response.ContentType = yaml ? YamlContentType : JsonContentType;
        context.Response.ContentLength = payload.Length;
        await context.Response.Body.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
    }

    internal async ValueTask<ReadOnlyMemory<byte>> GetYamlAsync(string documentName, Action registerEndpoints, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentName);
        var name = documentName.ToLowerInvariant();

        if (!DocumentNames.Contains(name, StringComparer.Ordinal))
            throw new InvalidOperationException($"OpenAPI document '{documentName}' is not declared in Portia's HTTP options.");

        return (await GetAsync(name, ct, registerEndpoints).ConfigureAwait(false)).Yaml;
    }

    async ValueTask<RenderedDocument> GetAsync(string name, CancellationToken ct, Action? registerEndpoints = null)
    {
        if (_rendered.TryGetValue(name, out var rendered))
            return rendered;

        await _gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (_rendered.TryGetValue(name, out rendered))
                return rendered;

            registerEndpoints?.Invoke();
            rendered = await RenderAsync(name, ct).ConfigureAwait(false);
            var candidates = new Dictionary<string, RenderedDocument>(_rendered, StringComparer.Ordinal) { [name] = rendered };

            foreach (var sibling in DocumentNames)
            {
                if (candidates.ContainsKey(sibling))
                    continue;

                try
                {
                    candidates.Add(sibling, await RenderAsync(sibling, ct).ConfigureAwait(false));
                }
                catch (Exception error) when (!ct.IsCancellationRequested && !FatalFailure.Contains(error))
                {
                    // The sibling's caller will see its generation error. A valid document can still be served.
                }
            }

            var conflicts = FindConflicts(candidates);
            ct.ThrowIfCancellationRequested();

            // A sibling can recover after a different document was already cached.
            foreach (var documentName in conflicts.Keys)
                _ = _rendered.TryRemove(documentName, out _);

            foreach (var (documentName, candidate) in candidates)
            {
                if (!conflicts.ContainsKey(documentName))
                    _ = _rendered.TryAdd(documentName, candidate);
            }

            if (conflicts.TryGetValue(name, out var conflict))
                throw new InvalidOperationException(conflict);

            return rendered;
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    async ValueTask<RenderedDocument> RenderAsync(string name, CancellationToken ct)
    {
        var document = await services.GetRequiredKeyedService<IOpenApiDocumentProvider>(name)
            .GetOpenApiDocumentAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var operations = new List<DocumentOperation>();
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (path, item) in document.Paths)
        {
            foreach (var (method, operation) in item.Operations ?? [])
            {
                if (string.IsNullOrWhiteSpace(operation.OperationId))
                    continue;

                if (!ids.Add(operation.OperationId))
                    throw new InvalidOperationException($"OpenAPI operationId '{operation.OperationId}' is duplicated in document '{name}'.");

                var endpoint = operation.Metadata?.TryGetValue(PortiaOpenApiOperationTransformer.EndpointDescriptionId, out var id) == true
                    ? id as string
                    : null;
                operations.Add(new DocumentOperation(operation.OperationId, method.Method, path, endpoint));
            }
        }

        return new RenderedDocument(Render(document, false), Render(document, true), operations);
    }

    static Dictionary<string, string> FindConflicts(Dictionary<string, RenderedDocument> documents)
    {
        var conflicts = new Dictionary<string, string>(StringComparer.Ordinal);
        var byId = documents.SelectMany(document => document.Value.Operations.Select(operation => (document.Key, operation)))
            .GroupBy(item => item.operation.Id, StringComparer.Ordinal);

        foreach (var group in byId)
        {
            if (!group.Select(item => (item.operation.Method, item.operation.Path, item.operation.Endpoint)).Distinct().Skip(1).Any())
                continue;

            var names = group.Select(item => item.Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var message = $"OpenAPI operationId '{group.Key}' is duplicated across documents '{string.Join("', '", names)}'.";

            foreach (var name in names)
                _ = conflicts.TryAdd(name, message);
        }

        return conflicts;
    }

    static ReadOnlyMemory<byte> Render(OpenApiDocument document, bool yaml)
    {
        using var buffer = new MemoryStream();
        using (var text = new StreamWriter(buffer, new UTF8Encoding(false), leaveOpen: true))
        {
            IOpenApiWriter writer = yaml ? new OpenApiYamlWriter(text) : new OpenApiJsonWriter(text);
            document.SerializeAs(OpenApiSpecVersion.OpenApi3_1, writer);
        }

        return buffer.ToArray();
    }

    readonly record struct DocumentOperation(string Id, string Method, string Path, string? Endpoint);

    sealed record RenderedDocument(ReadOnlyMemory<byte> Json, ReadOnlyMemory<byte> Yaml, IReadOnlyList<DocumentOperation> Operations);
}
