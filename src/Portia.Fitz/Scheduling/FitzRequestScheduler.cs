using System.Text.Json;

namespace Cntryl.Portia;

/// <summary>
///     Schedules requests for future or recurring dispatch through Fitz's schedule domain.
/// </summary>
/// <param name="schedule">The Fitz schedule client.</param>
/// <param name="serializer">The request serializer.</param>
/// <param name="catalog">Provides generated request routes.</param>
public sealed class FitzRequestScheduler(
    IScheduleClient schedule,
    IRequestSerializer serializer,
    RequestTransportCatalog? catalog = null) : IRequestScheduler
{
    readonly RequestTransportCatalog _catalog = catalog ?? (serializer as JsonRequestSerializer)?.Catalog
        ?? throw new ArgumentNullException(nameof(catalog));

    readonly IScheduleClient _schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
    readonly IRequestSerializer _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));

    /// <inheritdoc />
    public ValueTask<string> EnsureAsync<TRequest>(
        TRequest request,
        RequestScheduleOptions options,
        CancellationToken ct = default
    ) where TRequest : IRequest =>
        CreateAsync(request, options, stable: true, ct);

    /// <inheritdoc />
    public ValueTask<string> ScheduleAsync<TRequest>(
        TRequest request,
        RequestScheduleOptions options,
        CancellationToken ct = default
    ) where TRequest : IRequest =>
        CreateAsync(request, options, stable: false, ct);

    /// <inheritdoc />
    public async ValueTask CancelAsync(string scheduleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        await _schedule.CancelAsync(scheduleId, ct).ConfigureAwait(false);
    }

    async ValueTask<string> CreateAsync<TRequest>(
        TRequest request,
        RequestScheduleOptions options,
        bool stable,
        CancellationToken ct
    ) where TRequest : IRequest
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        var spec = options.Spec;
        spec.ValidateQueueHandoff();
        var registration = spec.EnqueueOnFiring
            ? _catalog.Get(request.GetType())
            : _catalog.Require(request.GetType(), RequestTransportId.Schedule);

        if (spec.EnqueueOnFiring)
            RequestScheduleSpec.RequireHandoffTransports(request, registration);

        if (!options.TryGetSystemIdentity(out var identity))
            throw new ArgumentException("Scheduled requests require one explicit system actor with an issued subject.", nameof(options));

        var route = FitzRouting.ResolveScheduleRoute(registration.Route, request, options.RouteValues);
        var metadata = options.ResolveMetadata(request, route, stable);
        var requestName = registration.Discriminator.Name;
        using var activity = PortiaTelemetry.StartSend(requestName, "schedule", "fitz");
        var started = PortiaTelemetry.StartTimestamp();
        var outcome = "success";

        try
        {
            ct.ThrowIfCancellationRequested();
            var traceContext = stable ? null : PortiaTelemetry.CaptureTraceContext();
            var requestEnvelope = _serializer.Serialize(request, null, metadata, traceContext);
            var version = spec.EnqueueOnFiring ? FitzScheduledRequestEnvelope.QueueVersion : FitzScheduledRequestEnvelope.DirectVersion;
            var scheduled = new FitzScheduledRequestEnvelope(version, identity.Subject, identity.Issuer, requestEnvelope.ToArray())
            {
                QueueDeliveryMode = spec.EnqueueOnFiring ? spec.DeliveryMode : null
            };
            var body = JsonSerializer.SerializeToUtf8Bytes(scheduled, FitzJsonContext.Default.FitzScheduledRequestEnvelope);
            var scheduleId = await _schedule
                .CreateAsync(route, spec.Cron, ToFitzDeliveryMode(spec.DeliveryMode), body.ToArray(), ct)
                .ConfigureAwait(false);
            var acceptedRoute = scheduleId ??
                           throw new InvalidOperationException("Scheduling the request did not return an identity.");
            PortiaTelemetry.RecordOutcome(activity, true, null);
            return acceptedRoute;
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
            PortiaTelemetry.TransportFinished(started, "schedule", "schedule", outcome);
        }
    }

    static ScheduleDeliveryMode ToFitzDeliveryMode(RequestScheduleDeliveryMode mode) => mode switch
    {
        RequestScheduleDeliveryMode.One => ScheduleDeliveryMode.Once,
        RequestScheduleDeliveryMode.Broadcast => ScheduleDeliveryMode.Broadcast,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}
