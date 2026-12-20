namespace Cntryl.Portia;

/// <summary>
///     Enqueues no-result requests onto a Fitz queue for later dispatch.
/// </summary>
/// <remarks>Fitz accepts enqueues before background persistence. Use committed events as the source of required work.</remarks>
/// <param name="queue">The Fitz queue client.</param>
/// <param name="serializer">The request serializer.</param>
/// <param name="catalog">Provides generated request routes.</param>
public sealed class FitzRequestQueuePublisher(
    IQueueClient queue,
    IRequestSerializer serializer,
    RequestTransportCatalog? catalog = null) : IRequestQueuePublisher
{
    internal const string Dependency = "fitz.queue";

    readonly RequestTransportCatalog _catalog = catalog ?? (serializer as JsonRequestSerializer)?.Catalog
        ?? throw new ArgumentNullException(nameof(catalog));

    readonly IQueueClient _queue = queue ?? throw new ArgumentNullException(nameof(queue));
    readonly IRequestSerializer _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));

    /// <inheritdoc />
    public async ValueTask EnqueueAsync<TRequest>(
        TRequest request,
        RequestQueueOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest, IQueuable
    {
        ArgumentNullException.ThrowIfNull(request);
        options?.Validate();

        var requestName = _catalog.Get(request.GetType()).Discriminator.Name;
        using var activity = PortiaTelemetry.StartSend(requestName, "queue", "fitz");
        var started = PortiaTelemetry.StartTimestamp();
        var outcome = "success";

        try
        {
            ct.ThrowIfCancellationRequested();
            var route = FitzRouting.ResolveQueueRoute(_catalog, request, options?.RouteValues ?? RequestRouteValues.None);
            var body = _serializer.Serialize(request, options?.ActorToken, options?.Metadata ?? RequestMetadata.FromRequest(request),
                PortiaTelemetry.CaptureTraceContext());

            if (options is null || options.Delay is null && options.TtlHours is null)
            {
                _ = await _queue.EnqueueAsync(route, body, (TimeSpan?)null, ct).ConfigureAwait(false);
            }
            else
            {
                _ = await _queue.EnqueueAsync(route, body, new QueueEnqueueOptions(options.Delay,
                    options.TtlHours is { } hours ? TimeSpan.FromHours(hours) : null), ct).ConfigureAwait(false);
            }

            PortiaTelemetry.RecordOutcome(activity, true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = "canceled";
            PortiaTelemetry.RecordCanceled(activity);
            throw;
        }
        catch (Exception ex)
        {
            outcome = "fault";
            PortiaTelemetry.RecordFault(activity, ex);
            throw;
        }
        finally
        {
            PortiaTelemetry.TransportFinished(started, "queue", "enqueue", outcome);
        }
    }
}
