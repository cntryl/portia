using System.Runtime.ExceptionServices;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Validates Fitz schedule firings and hands them off to the application's queue.</summary>
sealed class FitzScheduledRequestConsumer(
    IScheduleClient schedule,
    IRequestDeserializer serializer,
    string route,
    RequestTransportCatalog catalog,
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<FitzScheduledRequestConsumer>? logger = null,
    ScheduleRuntimeStatusRegistry? scheduleStatus = null,
    WorkerAdmission? admission = null,
    string queueDependency = FitzRequestQueuePublisher.Dependency
)
{
    const int MaxDeferredFirings = 32;
    const int MaxValidationRetryDelaySeconds = 30;

    readonly IScheduleClient _schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
    readonly IRequestDeserializer _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
    readonly RequestTransportCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    readonly IServiceScopeFactory _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
    readonly TimeProvider _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    readonly string[] _queueDependencies = [queueDependency];

    readonly string _route = string.IsNullOrWhiteSpace(route)
        ? throw new ArgumentException("A schedule route cannot be empty.", nameof(route))
        : route;

    internal bool MaintainSubscription { get; init; }

    internal async Task RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new List<Task>();
        var failure = new TaskCompletionSource<ExceptionDispatchInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capacity = Math.Min(MaxDeferredFirings, admission?.Maximum ?? MaxDeferredFirings);
        using var deferredSlots = new SemaphoreSlim(capacity, capacity);
        var token = stop.Token;

        try
        {
            if (MaintainSubscription)
            {
                await FitzApplicationWorkers.RetryAsync(nameof(FitzScheduleWorkerDefinition), ReadSubscriptionAsync,
                    TimeSpan.FromSeconds(1), _clock, logger, token).ConfigureAwait(false);
            }
            else
            {
                await ReadSubscriptionAsync(token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            await Task.WhenAll(pending).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            if (failure.Task.IsCompletedSuccessfully)
                failure.Task.Result.Throw();

            throw;
        }

        async Task ReadSubscriptionAsync(CancellationToken cancellation)
        {
            await using var subscription = await _schedule.SubscribeAsync(_route, cancellation).ConfigureAwait(false);

            await foreach (var notification in subscription.WithCancellation(cancellation).ConfigureAwait(false))
            {
                if (Translate(notification) is not { } firing)
                    continue;

                try
                {
                    var attempt = await TryValidateActorAsync(firing, cancellation).ConfigureAwait(false);

                    if (attempt.Actor is null && !attempt.Retry)
                        continue;

                    await deferredSlots.WaitAsync(cancellation).ConfigureAwait(false);
                    _ = pending.RemoveAll(task => task.IsCompletedSuccessfully);
                    pending.Add(DeliverDeferredAsync(firing, attempt.Actor, failure, deferredSlots, stop));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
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
        TaskCompletionSource<ExceptionDispatchInfo> failure,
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

            await EnqueueAsync(firing, actor, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RecordLost(firing.Route);
        }
        catch (Exception error)
        {
            _ = failure.TrySetResult(ExceptionDispatchInfo.Capture(error));
            await stop.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            _ = deferredSlots.Release();
        }
    }

    async Task EnqueueAsync(ScheduledFiring firing, ClaimsPrincipal actor, CancellationToken ct)
    {
        var requestName = firing.Envelope.Name ?? firing.Request.GetType().Name;
        var invocation = new ScheduleInvocation(firing.Route) { MessagingSystem = "fitz" };
        using var process = PortiaTelemetry.StartProcess(requestName, invocation, firing.Envelope.TraceContext);
        var accepted = false;
        WorkerAdmission.Permit? permit = null;

        try
        {
            if (!RequestActor.IsSystem(actor))
                throw new InvalidOperationException("A queued schedule firing requires an approved system actor.");

            if (admission is not null)
                permit = await admission.EnterAsync(_queueDependencies, false, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            await using var scope = _scopes.CreateAsyncScope();
            var handoff = scope.ServiceProvider.GetRequiredService<IScheduledRequestQueueHandoff>();
            await handoff.EnqueueAsync(new ScheduledRequestQueueDelivery(firing.Request, firing.Route, firing.QueueRouteValues,
                actor, firing.Metadata), ct).ConfigureAwait(false);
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

        RecordFiring(firing.Route, requestName, accepted ? RequestDeliveryOutcome.Completed : RequestDeliveryOutcome.Lost);
    }

    ScheduledFiring? Translate(ScheduleNotification notification)
    {
        try
        {
            var scheduled = JsonSerializer.Deserialize(notification.Payload.Span,
                                FitzJsonContext.Default.FitzScheduledRequestEnvelope)
                            ?? throw new InvalidOperationException("A fired schedule envelope deserialized to null.");

            if (scheduled.Version != FitzScheduledRequestEnvelope.QueueVersion ||
                scheduled.QueueDeliveryMode != FitzScheduledRequestEnvelope.SingleRecipient)
            {
                throw new UnsupportedScheduledEnvelopeException();
            }

            if (string.IsNullOrWhiteSpace(scheduled.SystemSubject) || string.IsNullOrWhiteSpace(scheduled.SystemIssuer))
                throw new InvalidOperationException("A fired schedule has an invalid system identity envelope.");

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

            RequestScheduleSpec.RequireHandoffTransports(request, registration);

            // The validator approves a system identity per fired route, so the request must be one that
            // declares this route; otherwise an entry could run another route's request as this principal.


            if (DeclaredRouteValues(registration.Route, request, notification.Route) is not { } values)
                throw new UndeclaredScheduleRouteException();

            return new ScheduledFiring(notification.Route, scheduled.SystemSubject, scheduled.SystemIssuer, request,
                envelope, values);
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
    static RequestRouteValues? DeclaredRouteValues(RequestRouteAttribute declared, IRequest request, string firedRoute)
    {
        const string prefix = "schedule://";

        if (!firedRoute.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        var segments = firedRoute[prefix.Length..].Split('/');

        if (segments.Length != 4)
            return null;

        var values = new RequestRouteValues(segments[0], segments[1], segments[2], segments[3]);
        return string.Equals(firedRoute, FitzRouting.ResolveScheduleRoute(declared, request, values),
            StringComparison.Ordinal) ? values : null;
    }

    // One validator call in a fresh scope. A definite rejection loses the firing; a thrown or transient
    // failure is recorded and left to the caller to retry.
    async ValueTask<ValidationAttempt> TryValidateActorAsync(ScheduledFiring firing, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var validator = scope.ServiceProvider.GetRequiredService<IScheduledRequestActorValidator>();
            var result = await validator.ValidateAsync(firing.Route, firing.Subject, firing.Issuer, ct).ConfigureAwait(false);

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

        if (scheduleStatus is null)
            PortiaTelemetry.RecordScheduleFiring(name, outcome, completedAt: now);
        else
            scheduleStatus.RecordFiring(route, name, outcome, now);
    }

    readonly record struct ValidationAttempt(ClaimsPrincipal? Actor, bool Retry);

    sealed record ScheduledFiring(
        string Route,
        string Subject,
        string Issuer,
        IRequest Request,
        DeserializedRequest Envelope,
        RequestRouteValues QueueRouteValues)
    {
        public RequestMetadata Metadata => Request is IIdentifiedRequest
            ? Envelope.Metadata
            : new RequestMetadata(Uuid.CreateVersion4(), Envelope.Metadata.CorrelationId, Envelope.Metadata.RequestId);
    }

    sealed class UnsupportedScheduledEnvelopeException() : InvalidOperationException(
        "The fired schedule is not a supported single-recipient queue handoff.");

    sealed class ScheduledActorValidationException(RequestError error) : Exception(
        $"Scheduled actor validation transiently failed with kind '{error.Kind}': {error.Message}");

    sealed class ScheduledQueueHandoffException(Exception cause) : Exception(
        $"Scheduled queue handoff failed ({cause.GetType().Name}).");

    sealed class UndeclaredScheduleRouteException() : InvalidOperationException(
        "A fired schedule's request does not declare the fired route.");

    sealed class UntranslatableScheduledRequestException(Exception cause) : Exception(
        $"A fired schedule entry could not be translated ({cause.GetType().Name}) and was dropped.");
}
