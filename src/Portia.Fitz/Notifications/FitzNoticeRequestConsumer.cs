using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Receives request notifications published over Fitz notice fanout.
/// </summary>
/// <param name="notice">The Fitz notice client.</param>
/// <param name="serializer">The request serializer.</param>
/// <param name="route">The concrete Fitz notice route to subscribe to (<c>notice://realm/area/resource</c>).</param>
/// <param name="catalog">Validates the request's declared transport capability.</param>
/// <param name="logger">Reports a delivery that cannot be translated.</param>
public sealed class FitzNoticeRequestConsumer(
    INoticeClient notice,
    IRequestDeserializer serializer,
    string route,
    RequestTransportCatalog catalog,
    ILogger<FitzNoticeRequestConsumer>? logger = null) : IRequestNotificationConsumer
{
    readonly RequestTransportCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    readonly INoticeClient _notice = notice ?? throw new ArgumentNullException(nameof(notice));

    readonly string _route = string.IsNullOrWhiteSpace(route)
        ? throw new ArgumentException("A notice route cannot be empty.", nameof(route))
        : route;

    readonly IRequestDeserializer _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));

    /// <inheritdoc />
    public async IAsyncEnumerable<RequestNotification> ReadAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // A Fitz notice subscription is itself a pull-based IAsyncEnumerable (as of
        // Cntryl.Fitz.Abstractions) — no callback bridging needed here anymore.
        await using var subscription = await _notice.SubscribeAsync(_route, ct).ConfigureAwait(false);

        await foreach (var message in subscription.WithCancellation(ct).ConfigureAwait(false))
        {
            // This transport never redelivers, so a message that cannot be translated is lost
            // either way. Losing it must not also end the subscription and take every later
            // notification with it, so the failure is reported and the message dropped — the same
            // per-delivery isolation the queue consumer gets from deferring its own payload.
            if (Translate(message, ct) is { } notification)
            {
                yield return notification;
            }
        }
    }

    RequestNotification? Translate(NoticeMessage message, CancellationToken ct)
    {
        try
        {
            var envelope = _serializer.DeserializeEnvelope(message.Body);
            var request = envelope.Request as IRequest
                          ?? throw new InvalidOperationException(
                              "A Fitz notice message deserialized to a result-bearing request; only no-result requests can be published over notice.");

            var registration = _catalog.Get(request.GetType());

            if (!registration.Transports.Contains(RequestTransportId.Notice) ||
                !FitzRouting.MatchesNoticeDelivery(registration.Route, message.Route, request))
            {
                throw new InvalidRequestTransportException(request, RequestTransportId.Notice);
            }

            return new RequestNotification(request, envelope.ActorToken, envelope.Metadata,
                new NoticeInvocation(message.Route) { MessagingSystem = "fitz" }, envelope.TraceContext,
                Name: envelope.Name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            PortiaTelemetry.RecordLostDelivery("unknown", "notice", logger);
            PortiaTelemetry.RecordDelivery("unknown", "notice", RequestDeliveryOutcome.Lost);
            return null;
        }
    }
}
