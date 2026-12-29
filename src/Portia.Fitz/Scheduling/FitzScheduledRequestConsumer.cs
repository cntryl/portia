using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Receives requests as their Fitz schedule entries fire.
/// </summary>
/// <param name="schedule">The Fitz schedule client.</param>
/// <param name="serializer">The request serializer.</param>
/// <param name="route">The concrete Fitz schedule route to subscribe to (<c>schedule://realm/area/resource/operation</c>).</param>
/// <param name="catalog">Validates the request's declared transport capability.</param>
/// <param name="actorValidator">Maps the untrusted scheduled identity assertion to an approved principal.</param>
/// <param name="logger">Reports a delivery that cannot be translated.</param>
/// <param name="timeProvider">Controls the backoff between transient validation failures.</param>
public sealed class FitzScheduledRequestConsumer(
    IScheduleClient schedule,
    IRequestDeserializer serializer,
    string route,
    RequestTransportCatalog catalog,
    IScheduledRequestActorValidator actorValidator,
    ILogger<FitzScheduledRequestConsumer>? logger = null,
    TimeProvider? timeProvider = null) : IRequestNotificationConsumer
{
    const int MaxDeferredFirings = 32;
    const int MaxValidationRetryDelaySeconds = 30;

    readonly IScheduledRequestActorValidator _actorValidator =
        actorValidator ?? throw new ArgumentNullException(nameof(actorValidator));

    readonly RequestTransportCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    readonly string _route = string.IsNullOrWhiteSpace(route)
        ? throw new ArgumentException("A schedule route cannot be empty.", nameof(route))
        : route;

    readonly IScheduleClient _schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
    readonly WorkerAdmission? _admission;
    readonly string[] _queueDependencies = [];
    readonly IServiceScopeFactory? _scopes;
    readonly ScheduleRuntimeStatusRegistry? _scheduleStatus;
    readonly IRequestDeserializer _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));

    internal FitzScheduledRequestConsumer(
        IScheduleClient schedule,
        IRequestDeserializer serializer,
        string route,
        RequestTransportCatalog catalog,
        IServiceScopeFactory scopes,
        TimeProvider timeProvider,
        ILogger<FitzScheduledRequestConsumer>? logger = null,
        ScheduleRuntimeStatusRegistry? scheduleStatus = null,
        WorkerAdmission? admission = null,
        string queueDependency = FitzRequestQueuePublisher.Dependency
    )
        : this(schedule, serializer, route, catalog, ScopedValidatorSentinel.Instance, logger, timeProvider)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _scheduleStatus = scheduleStatus;
        _admission = admission;
        _queueDependencies = [queueDependency];
    }

    internal bool MaintainSubscription { get; init; }
    int DeferredCapacity => Math.Min(MaxDeferredFirings, _admission?.Maximum ?? MaxDeferredFirings);

    /// <inheritdoc />
    public async IAsyncEnumerable<RequestNotification> ReadAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // A hosted direct dispatch can wait for operations capacity while a queue handoff can proceed.
        // Shed the newest direct firing when its buffer is full so the subscription keeps reading.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hosted = _scopes is not null;
        var output = Channel.CreateBounded<RequestNotification>(new BoundedChannelOptions(hosted ? DeferredCapacity : 1)
        {
            SingleReader = true,
            FullMode = hosted ? BoundedChannelFullMode.DropWrite : BoundedChannelFullMode.Wait
        }, dropped => RecordFiring(((ScheduleInvocation)dropped.Invocation).Route,
            dropped.Name ?? dropped.Request.GetType().Name, RequestDeliveryOutcome.Skipped));
        var pump = PumpAsync(output.Writer, stop);

        try
        {
            await foreach (var notification in output.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return notification;
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await pump.ConfigureAwait(false);

            while (output.Reader.TryRead(out var abandoned))
            {
                RecordLost(((ScheduleInvocation)abandoned.Invocation).Route);
            }
        }
    }

    async Task PumpAsync(ChannelWriter<RequestNotification> output, CancellationTokenSource stop)
    {
        var ct = stop.Token;
        var pending = new List<Task>();
        var capacity = DeferredCapacity;
        using var deferredSlots = new SemaphoreSlim(capacity, capacity);

        try
        {
            // Keep pending work and its capacity on the listener across both faults and
            // clean disconnects. A single, explicitly enumerated subscription still ends.
            if (MaintainSubscription)
            {
                await FitzApplicationWorkers.RetryAsync(nameof(FitzScheduleWorkerDefinition), ReadSubscriptionAsync,
                    TimeSpan.FromSeconds(1), _clock, logger, ct).ConfigureAwait(false);
            }
            else
            {
                await ReadSubscriptionAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            await Task.WhenAll(pending).ConfigureAwait(false);
            _ = output.TryComplete();
        }
        catch (Exception ex)
        {
            await stop.CancelAsync().ConfigureAwait(false);

            await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _ = output.TryComplete(ex);
        }

        async Task ReadSubscriptionAsync(CancellationToken token)
        {
            await using var subscription = await _schedule.SubscribeAsync(_route, token).ConfigureAwait(false);

            await foreach (var notification in subscription.WithCancellation(token).ConfigureAwait(false))
            {
                if (Translate(notification) is not { } firing)
                    continue;

                try
                {
                    var attempt = await TryValidateActorAsync(firing, token).ConfigureAwait(false);

                    if (attempt.Actor is { } actor && firing.QueueRouteValues is null)
                    {
                        await output.WriteAsync(firing.Deliver(actor), token).ConfigureAwait(false);
                    }
                    else if (attempt.Actor is not null || attempt.Retry)
                    {
                        await deferredSlots.WaitAsync(token).ConfigureAwait(false);
                        _ = pending.RemoveAll(task => task.IsCompletedSuccessfully);
                        pending.Add(DeliverDeferredAsync(firing, attempt.Actor, output, deferredSlots, stop));
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    RecordLost(firing.Route);
                    throw;
                }
            }
        }
    }

    async Task DeliverDeferredAsync(
        ScheduledFiring firing,
        ClaimsPrincipal? actor,
        ChannelWriter<RequestNotification> output,
        SemaphoreSlim deferredSlots,
        CancellationTokenSource stop
    )
    {
        var ct = stop.Token;

        try
        {
            var delaySeconds = 1;

            while (actor is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), _clock, ct).ConfigureAwait(false);
                var result = await TryValidateActorAsync(firing, ct).ConfigureAwait(false);
                actor = result.Actor;

                if (actor is null && !result.Retry)
                    return;

                delaySeconds = Math.Min(delaySeconds * 2, MaxValidationRetryDelaySeconds);
            }

            var delivery = firing.Deliver(actor);

            if (firing.QueueRouteValues is { } values)
                await EnqueueAsync(firing.Route, delivery, actor, values, ct).ConfigureAwait(false);
            else
                await output.WriteAsync(delivery, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RecordLost(firing.Route);
        }
        catch (Exception failure)
        {
            // Normal validation and publication failures have already been handled. Surface
            // unexpected task failures immediately even if the subscription stays open.
            _ = output.TryComplete(failure);
            await stop.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            _ = deferredSlots.Release();
        }
    }

    async Task EnqueueAsync(
        string route,
        RequestNotification delivery,
        ClaimsPrincipal actor,
        RequestRouteValues routeValues,
        CancellationToken ct
    )
    {
        var requestName = delivery.Name ?? delivery.Request.GetType().Name;
        using var process = PortiaTelemetry.StartProcess(requestName, delivery.Invocation, delivery.TraceContext);
        var accepted = false;
        WorkerAdmission.Permit? permit = null;

        try
        {
            if (!RequestActor.IsSystem(actor))
                throw new InvalidOperationException("A queued schedule firing requires an approved system actor.");

            if (_scopes is null)
                throw new InvalidOperationException("Queued schedule firings require a hosted schedule consumer.");

            if (_admission is not null)
                permit = await _admission.EnterAsync(_queueDependencies, false, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            await using var scope = _scopes.CreateAsyncScope();
            var handoff = scope.ServiceProvider.GetRequiredService<IScheduledRequestQueueHandoff>();
            await handoff.EnqueueAsync(new ScheduledRequestQueueDelivery(delivery.Request, route, routeValues,
                actor, delivery.Metadata), ct).ConfigureAwait(false);
            accepted = true;
            permit?.Succeed();
            PortiaTelemetry.RecordOutcome(process, true, null);
        }
        catch (OperationCanceledException) when (!accepted && ct.IsCancellationRequested)
        {
            PortiaTelemetry.RecordCanceled(process);
            throw;
        }
        catch (Exception ex) when (!FatalFailure.Contains(ex))
        {
            var reported = new ScheduledQueueHandoffException(ex);

            if (!accepted)
            {
                permit?.Fail(ex);
                PortiaTelemetry.RecordFault(process, reported);
            }

            PortiaTelemetry.RecordRunnerFault(nameof(FitzScheduledRequestConsumer),
                accepted ? RunnerFaultStage.Cleanup : RunnerFaultStage.Execution, reported, logger, recordException: false);
        }
        finally
        {
            permit?.Dispose();
        }

        RecordFiring(route, requestName, accepted ? RequestDeliveryOutcome.Completed : RequestDeliveryOutcome.Lost);
    }

    ScheduledFiring? Translate(ScheduleNotification notification)
    {
        try
        {
            var scheduled = JsonSerializer.Deserialize(notification.Payload.Span,
                                FitzJsonContext.Default.FitzScheduledRequestEnvelope)
                            ?? throw new InvalidOperationException("A fired schedule envelope deserialized to null.");

            var queued = scheduled.Version == FitzScheduledRequestEnvelope.QueueVersion;

            if ((scheduled.Version, scheduled.QueueDeliveryMode) is not (
                    (FitzScheduledRequestEnvelope.DirectVersion, null) or
                    (FitzScheduledRequestEnvelope.QueueVersion, RequestScheduleDeliveryMode.One))
                || string.IsNullOrWhiteSpace(scheduled.SystemSubject) || string.IsNullOrWhiteSpace(scheduled.SystemIssuer))
            {
                throw new InvalidOperationException("A fired schedule has an invalid system identity envelope.");
            }


            var envelope = _serializer.DeserializeEnvelope(scheduled.RequestEnvelope);

            if (envelope.ActorToken is not null)
            {
                throw new InvalidOperationException(
                    "A durable schedule request envelope cannot contain an actor token.");
            }


            var request = envelope.Request as IRequest
                          ?? throw new InvalidOperationException(
                              "A fired Fitz schedule entry deserialized to a result-bearing request; only no-result requests can be scheduled.");

            var registration = _catalog.Get(request.GetType());

            if (queued)
                RequestScheduleSpec.RequireHandoffTransports(request, registration);
            else if (!registration.Transports.Contains(RequestTransportId.Schedule))
                throw new InvalidRequestTransportException(request, RequestTransportId.Schedule);

            // The validator approves a system identity per fired route, so the request must be one that
            // declares this route; otherwise an entry could run another route's request as this principal.


            if (DeclaredRouteValues(request, notification.Route) is not { } values)
                throw new UndeclaredScheduleRouteException();

            return new ScheduledFiring(notification.Route, scheduled.SystemSubject, scheduled.SystemIssuer, request,
                envelope, queued ? values : null);
        }
        catch (Exception ex) when (!FatalFailure.Contains(ex))
        {
            // Only the failure's type is reported: the route and payload can carry tenant data.
            PortiaTelemetry.RecordRunnerFault(nameof(FitzScheduledRequestConsumer), RunnerFaultStage.Validation,
                new UntranslatableScheduledRequestException(ex), logger);
            RecordLost(notification.Route);
            return null;
        }
    }

    // Resolves the request's own schedule route with the fired route's segments as values, so only
    // the request type's wildcarded segments can vary.
    RequestRouteValues? DeclaredRouteValues(IRequest request, string firedRoute)
    {
        const string prefix = "schedule://";

        if (!firedRoute.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        var segments = firedRoute[prefix.Length..].Split('/');

        if (segments.Length != 4)
            return null;

        var values = new RequestRouteValues(segments[0], segments[1], segments[2], segments[3]);
        return string.Equals(firedRoute, FitzRouting.ResolveScheduleRoute(_catalog, request, values),
            StringComparison.Ordinal) ? values : null;
    }

    // One validator call in a fresh scope. A definite rejection loses the firing; a thrown or transient
    // failure is recorded and left to the caller to retry.
    async ValueTask<ValidationAttempt> TryValidateActorAsync(ScheduledFiring firing, CancellationToken ct)
    {
        try
        {
            Result<ClaimsPrincipal> result;

            if (_scopes is null)
            {
                result = await _actorValidator.ValidateAsync(firing.Route, firing.Subject, firing.Issuer, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await using var scope = _scopes.CreateAsyncScope();
                var validator = scope.ServiceProvider.GetRequiredService<IScheduledRequestActorValidator>();
                result = await validator.ValidateAsync(firing.Route, firing.Subject, firing.Issuer, ct)
                    .ConfigureAwait(false);
            }


            if (result.IsSuccess)
                return new ValidationAttempt(result.Value, false);

            if (!result.Error!.IsTransient)
            {
                RecordLost(firing.Route);
                return new ValidationAttempt(null, false);
            }


            PortiaTelemetry.RecordRunnerFault(nameof(FitzScheduledRequestConsumer), RunnerFaultStage.Validation,
                new ScheduledActorValidationException(result.Error), logger);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!FatalFailure.Contains(ex))
        {
            PortiaTelemetry.RecordRunnerFault(nameof(FitzScheduledRequestConsumer), RunnerFaultStage.Validation,
                ex, logger);
        }

        return new ValidationAttempt(null, true);
    }

    void RecordLost(string route) => RecordFiring(route, "unknown", RequestDeliveryOutcome.Lost);

    void RecordFiring(string route, string name, RequestDeliveryOutcome outcome)
    {
        if (outcome == RequestDeliveryOutcome.Lost)
            PortiaTelemetry.RecordLostDelivery(name, "schedule", logger);

        PortiaTelemetry.RecordDelivery(name, "schedule", outcome);
        var now = _clock.GetUtcNow();

        if (_scheduleStatus is null)
            PortiaTelemetry.RecordScheduleFiring(name, outcome, completedAt: now);
        else
            _scheduleStatus.RecordFiring(route, name, outcome, now);
    }

    readonly record struct ValidationAttempt(ClaimsPrincipal? Actor, bool Retry);

    sealed record ScheduledFiring(
        string Route,
        string Subject,
        string Issuer,
        IRequest Request,
        DeserializedRequest Envelope,
        RequestRouteValues? QueueRouteValues)
    {
        public RequestNotification Deliver(ClaimsPrincipal actor) =>
            new(Request, null,
                Request is IIdentifiedRequest
                    ? Envelope.Metadata
                    : new RequestMetadata(Uuid.CreateVersion4(), Envelope.Metadata.CorrelationId,
                        Envelope.Metadata.RequestId),
                new ScheduleInvocation(Route) { MessagingSystem = "fitz" }, Envelope.TraceContext,
                actor, Envelope.Name);
    }

    sealed class ScopedValidatorSentinel : IScheduledRequestActorValidator
    {
        public static ScopedValidatorSentinel Instance { get; } = new();

        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(
            string route,
            string subject,
            string issuer,
            CancellationToken ct = default
        ) =>
            throw new InvalidOperationException("The hosted scheduled validator must be resolved from a scope.");
    }

    sealed class ScheduledActorValidationException(RequestError error) : Exception(
        $"Scheduled actor validation transiently failed with kind '{error.Kind}': {error.Message}");

    sealed class ScheduledQueueHandoffException(Exception cause) : Exception(
        $"Scheduled queue handoff failed ({cause.GetType().Name}).");

    sealed class UndeclaredScheduleRouteException() : InvalidOperationException(
        "A fired schedule's request does not declare the fired route.");

    sealed class UntranslatableScheduledRequestException(Exception cause) : Exception(
        $"A fired schedule entry could not be translated ({cause.GetType().Name}) and was dropped.");
}
