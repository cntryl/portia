using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Cntryl.Portia;

public static partial class PortiaHttpBinding
{
    const string JsonMediaTypeRequired = "Request bodies must declare a JSON content type.";

    static readonly ReadOnlyMemory<byte> EmptyObjectUtf8 = "{}"u8.ToArray();

    /// <summary>Reads one bounded JSON object request body.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <param name="bodyRequired">Whether an empty body is rejected rather than read as <c>{}</c>.</param>
    /// <param name="ct">A token that can cancel the read.</param>
    /// <returns>The parsed body, or an empty object when the body was empty and optional.</returns>
    /// <exception cref="HttpPayloadTooLargeException">The body exceeds <c>PortiaHttpOptions.MaxJsonBodyBytes</c>.</exception>
    /// <exception cref="HttpUnsupportedMediaTypeException">
    ///     The request declares a non-JSON content type, or carries a body without declaring one.
    /// </exception>
    public static async ValueTask<JsonDocument> ReadJsonBodyAsync(
        HttpContext context,
        bool bodyRequired,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        // A cross-site page can send a text/plain or untyped body without a CORS preflight, and that
        // body can still be valid JSON, so only a declared JSON media type is read as JSON. A request
        // without a content type is accepted only when it carries no body.
        var declaresJson = context.Request.HasJsonContentType();

        if (!declaresJson && (context.Request.ContentType is not null || context.Request.ContentLength > 0))
            throw new HttpUnsupportedMediaTypeException(JsonMediaTypeRequired);

        var maximum = MaximumBodyBytes(context);

        if (context.Request.ContentLength > 0 && context.Request.ContentLength > maximum)
            throw new HttpPayloadTooLargeException();

        // The server owns the request stream. Parse directly through the body limit so the
        // document uses System.Text.Json's pooled buffer without a second request-sized buffer.
        var body = new LimitedRequestBodyStream(context.Request.Body, maximum);

        try
        {
            if (declaresJson)
            {
                var json = GetJsonOptions(context);
                return await JsonDocument.ParseAsync(body, new JsonDocumentOptions
                {
                    AllowTrailingCommas = json.AllowTrailingCommas,
                    CommentHandling = json.ReadCommentHandling,
                    MaxDepth = json.MaxDepth
                }, ct).ConfigureAwait(false);
            }

            // An unframed request without a media type can still contain a body.
            await body.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);

            if (body.Position != 0)
                throw new HttpUnsupportedMediaTypeException(JsonMediaTypeRequired);
        }
        catch (JsonException) when (body.Position == 0)
        {
            // The parser treats an empty stream as malformed. Binding applies its own empty-body rule.
        }
        catch (BadHttpRequestException ex) when (IsServerBodyLimit(ex))
        {
            throw new HttpPayloadTooLargeException();
        }

        return bodyRequired
            ? throw new BadHttpRequestException("Missing required request body.")
            : JsonDocument.Parse(EmptyObjectUtf8);
    }
}
