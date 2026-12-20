using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Consumes requests off a queue and dispatches each to the request bus, so a command's handler
///     is the same regardless of whether it originated over HTTP, a queue, or RPC.
/// </summary>
/// <param name="consumer">The long-lived transport consumer.</param>
/// <param name="scopeFactory">Creates each delivery's application dependencies and optional terminal observer.</param>
/// <param name="logger">Reports failed deliveries.</param>
public sealed class QueueRunner(
    IRequestQueueConsumer consumer,
    IQueueDeliveryScopeFactory scopeFactory,
    ILogger<QueueRunner>? logger = null)
{
    readonly IRequestQueueConsumer _consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
    readonly ILogger<QueueRunner>? _logger = logger;

    readonly IQueueDeliveryScopeFactory _scopeFactory =
        scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));

    /// <summary>
    ///     Reserves and dispatches queued requests until the queue is exhausted or cancellation is
    ///     requested. A request is completed after its handler succeeds. Permanent handler failures,
    ///     actor-validation failures, and retryable or unexpected failures at the configured
    ///     terminal attempt are optionally reported to the application terminal observer and then
    ///     abandoned without acknowledgment, leaving redelivery and dead-letter policy to the
    ///     transport. Retryable or unexpected failures below the threshold are also abandoned for
    ///     redelivery.
    /// </summary>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A task representing the run.</returns>
    public async Task RunAsync(CancellationToken ct = default)
    {
        await using (var startupScope = await _scopeFactory.CreateAsync(ct).ConfigureAwait(false))
        {
            ValidateScope(startupScope);
        }

        await foreach (var queued in _consumer.ReadAsync(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            var requestName = "unknown";
            var transport = "queue";
            var deliveryOutcome = RequestDeliveryOutcome.Fault;
            Activity? process = null;
            var dispositionStarted = false;

            try
            {
                await using var scope = await _scopeFactory.CreateAsync(ct).ConfigureAwait(false);
                ValidateScope(scope);

                if (scope.Options.TerminalAttempt is > 0 && !queued.SupportsDurableAttempts)
                {
                    throw new QueueConfigurationException(
                        "QueueRunnerOptions.TerminalAttempt requires a transport with a durable delivery-attempt count.");
                }


                try
                {
                    if (!ct.IsCancellationRequested && queued.ReservationCancellation.IsCancellationRequested)
                        continue;

                    RequestInvocation invocation;
                    IRequest request;
                    RequestMetadata metadata;
                    RequestTraceContext? traceContext;
                    string? actorToken;
                    string? wireName;

                    try
                    {
                        invocation = queued.Invocation;
                        transport = invocation.TransportName;
                        wireName = queued.Name;
                        requestName = wireName ?? "unknown";
                        request = queued.Request;
                        metadata = queued.Metadata;
                        traceContext = queued.TraceContext;
                        actorToken = queued.ActorToken;
                    }
                    catch (InvalidRequestTransportException mismatch)
                    {
                        var safeInvocation = TryReadInvocation(queued);
                        transport = safeInvocation.TransportName;
                        process = PortiaTelemetry.StartProcess(requestName, safeInvocation, null);
                        RequestMetadata? safeMetadata = null;

                        try
                        {
                            safeMetadata = queued.Metadata;
                        }
                        catch
                        {
                            // The transport mismatch remains the primary terminal reason.
                        }


                        dispositionStarted = true;
                        deliveryOutcome = await HandleTerminalAsync(scope, queued, null, mismatch,
                                QueuedRequestTerminalReason.InvalidTransport, requestName, ct, mismatch.Request,
                                safeMetadata, safeInvocation, false)
                            .ConfigureAwait(false);
                        continue;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        var safeInvocation = TryReadInvocation(queued);
                        transport = safeInvocation.TransportName;
                        process = PortiaTelemetry.StartProcess(requestName, safeInvocation, null);
                        dispositionStarted = true;
                        deliveryOutcome = await HandleReadFailureAsync(scope, queued, ex, requestName, safeInvocation,
                                ct)
                            .ConfigureAwait(false);
                        continue;
                    }


                    using var delivery =
                        CancellationTokenSource.CreateLinkedTokenSource(ct, queued.ReservationCancellation);
                    var facts = RequestDelivery.For(request, wireName, invocation, metadata,
                        actorToken, traceContext, scope.TimeProvider);
                    process = PortiaTelemetry.StartProcess(facts.Name, facts.Invocation, facts.TraceContext);
                    var dispatch = await RequestDispatch.SendInProcessAsync(scope.ActorValidator, scope.Bus, request,
                            facts, process, delivery.Token)
                        .ConfigureAwait(false);

                    // A lost reservation returned the delivery to the transport, which redelivers it and
                    // reports why it gave the reservation up: this runner no longer owns the delivery and
                    // must not dead-letter, abandon, or acknowledge it. A stopping host can cancel the
                    // reservation along with it, which is a shutdown instead.
                    if (!ct.IsCancellationRequested && queued.ReservationCancellation.IsCancellationRequested)
                    {
                        continue;
                    }

                    if (!dispatch.WasDispatched)
                    {
                        dispositionStarted = true;
                        deliveryOutcome = await HandleTerminalAsync(scope, queued, dispatch.Outcome.Error, null,
                                QueuedRequestTerminalReason.ActorValidationFailure, requestName, ct, request, metadata,
                                invocation)
                            .ConfigureAwait(false);
                    }
                    else if (dispatch.Outcome.IsSuccess)
                    {
                        // The request was handled, so it is never dead-lettered: a refused acknowledgment
                        // leaves the delivery with the transport, whose redelivery is the at-least-once path.
                        try
                        {
                            dispositionStarted = true;
                            await queued.CompleteAsync(ct).ConfigureAwait(false);
                            deliveryOutcome = RequestDeliveryOutcome.Completed;
                        }
                        catch (Exception acknowledgmentException) when (!ct.IsCancellationRequested)
                        {
                            PortiaTelemetry.RecordFault(process, acknowledgmentException);
                            PortiaTelemetry.RecordRunnerFault(nameof(QueueRunner), RunnerFaultStage.Cleanup,
                                acknowledgmentException, _logger, recordException: false);
                        }
                    }
                    else if (dispatch.Outcome.Error is { IsTransient: false } permanent)
                    {
                        dispositionStarted = true;
                        deliveryOutcome = await HandleTerminalAsync(scope, queued, permanent, null,
                                QueuedRequestTerminalReason.PermanentFailure, requestName, ct, request, metadata,
                                invocation)
                            .ConfigureAwait(false);
                    }
                    else if (IsRetryLimitReached(scope, queued))
                    {
                        dispositionStarted = true;
                        deliveryOutcome = await HandleTerminalAsync(scope, queued, dispatch.Outcome.Error, null,
                                QueuedRequestTerminalReason.RetryLimitReached, requestName, ct, request, metadata,
                                invocation)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        dispositionStarted = true;
                        await ReleaseAsync(scope, queued, ct).ConfigureAwait(false);
                        deliveryOutcome = RequestDeliveryOutcome.Abandoned;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                                           ex is not TerminalHandlerFailureException)
                {
                    if (ex is InvalidRequestTransportException mismatch)
                    {
                        if (dispositionStarted)
                            throw;

                        dispositionStarted = true;
                        deliveryOutcome = await HandleTerminalAsync(scope, queued, null, mismatch,
                                QueuedRequestTerminalReason.InvalidTransport, requestName, ct, mismatch.Request)
                            .ConfigureAwait(false);
                        continue;
                    }

                    // Cancellation that came from the lost reservation is the transport's to report; any
                    // other failure is still this delivery's own.
                    var reservationLost = queued.ReservationCancellation.IsCancellationRequested;

                    if (!reservationLost || ex is not OperationCanceledException)
                    {
                        if (process?.GetTagItem("portia.outcome") is not "fault")
                            PortiaTelemetry.RecordFault(process, ex);

                        PortiaTelemetry.RecordRunnerFault(nameof(QueueRunner), RunnerFaultStage.Execution, ex, _logger,
                            recordException: false);
                    }


                    if (reservationLost)
                        continue;
                    // A failed release or acknowledgment has an unknown transport outcome.
                    // It must not be mistaken for a processing failure and release the same lease twice.
                    if (dispositionStarted)
                        throw;

                    // An unrecognized exception's retriability is unknown; abandoning (rather than
                    // silently dropping the request) is the safer default.
                    if (IsRetryLimitReached(scope, queued))
                    {
                        dispositionStarted = true;
                        deliveryOutcome = await HandleTerminalAsync(scope, queued, null, ex,
                                QueuedRequestTerminalReason.RetryLimitReached, requestName, ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        dispositionStarted = true;
                        await ReleaseAsync(scope, queued, ct).ConfigureAwait(false);
                        deliveryOutcome = RequestDeliveryOutcome.Abandoned;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                deliveryOutcome = RequestDeliveryOutcome.Canceled;
                PortiaTelemetry.RecordCanceled(process);
                throw;
            }
            catch (Exception ex)
            {
                if (process?.GetTagItem("portia.outcome") is not "fault")
                    PortiaTelemetry.RecordFault(process, ex);

                throw;
            }
            finally
            {
                using (process)
                    PortiaTelemetry.RecordDelivery(requestName, transport, deliveryOutcome);
            }
        }
    }

    static bool IsRetryLimitReached(IQueueDeliveryScope scope, IQueuedRequest queued) =>
        scope.Options.TerminalAttempt is { } terminal && queued.Attempt >= terminal;

    static void ValidateScope(IQueueDeliveryScope scope) => scope.Options.Validate();

    static ValueTask ReleaseAsync(IQueueDeliveryScope scope, IQueuedRequest queued, CancellationToken ct, bool requireBackoff = false)
    {
        ct.ThrowIfCancellationRequested();
        queued.ReservationCancellation.ThrowIfCancellationRequested();
        return scope.Options.RetryDelay is { } delay && (!requireBackoff || delay > TimeSpan.Zero)
            ? queued.RetryAsync(delay, ct)
            : queued.AbandonAsync(ct);
    }

    static RequestInvocation TryReadInvocation(IQueuedRequest queued)
    {
        try
        {
            return queued.Invocation;
        }
        catch
        {
            return new QueueInvocation("unknown", 0);
        }
    }

    async ValueTask<RequestDeliveryOutcome> HandleReadFailureAsync(
        IQueueDeliveryScope scope,
        IQueuedRequest queued,
        Exception exception,
        string requestName,
        RequestInvocation invocation,
        CancellationToken ct
    )
    {
        if (!ct.IsCancellationRequested && queued.ReservationCancellation.IsCancellationRequested)
            return RequestDeliveryOutcome.Fault;

        var kind = RequestEnvelopeFailure.GetKind(exception);

        if (kind is RequestEnvelopeFailureKind.NewerContractVersion)
        {
            // Keep the original delivery available to a compatible worker and use the transport's backoff in immediate-retry mode.
            await ReleaseAsync(scope, queued, ct, requireBackoff: true).ConfigureAwait(false);
            return RequestDeliveryOutcome.Abandoned;
        }

        var permanent = exception is JsonException || kind is RequestEnvelopeFailureKind.Permanent;
        var terminal = permanent
            ? QueuedRequestTerminalReason.DeserializationFailure
            : QueuedRequestTerminalReason.RetryLimitReached;

        if (permanent || IsRetryLimitReached(scope, queued))
        {
            if (!permanent && kind is null)
            {
                PortiaTelemetry.RecordRunnerFault(nameof(QueueRunner), RunnerFaultStage.Execution, exception, _logger);
            }

            return await HandleTerminalAsync(scope, queued, null, exception, terminal, requestName, ct,
                    invocation: invocation, readQueuedFields: false)
                .ConfigureAwait(false);
        }


        PortiaTelemetry.RecordRunnerFault(nameof(QueueRunner), RunnerFaultStage.Execution, exception, _logger);
        await ReleaseAsync(scope, queued, ct).ConfigureAwait(false);
        return RequestDeliveryOutcome.Abandoned;
    }

    async ValueTask<RequestDeliveryOutcome> HandleTerminalAsync(
        IQueueDeliveryScope scope,
        IQueuedRequest queued,
        RequestError? error,
        Exception? exception,
        QueuedRequestTerminalReason reason,
        string requestName,
        CancellationToken ct,
        IRequest? request = null,
        RequestMetadata? metadata = null,
        RequestInvocation? invocation = null,
        bool readQueuedFields = true
    )
    {
        if (!ct.IsCancellationRequested && queued.ReservationCancellation.IsCancellationRequested)
            return RequestDeliveryOutcome.Fault;

        if (scope.TerminalHandler is { } terminalHandler)
        {
            try
            {
                await terminalHandler.HandleAsync(new QueuedRequestFailureContext(
                            request ?? (readQueuedFields ? queued.Request : null),
                            metadata ?? (readQueuedFields ? queued.Metadata : null),
                            invocation ?? TryReadInvocation(queued), queued.Attempt, error, exception)
                { Reason = reason }, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception handlerException) when (!ct.IsCancellationRequested)
            {
                throw new TerminalHandlerFailureException(handlerException);
            }
        }

        try
        {
            await ReleaseAsync(scope, queued, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested && queued.ReservationCancellation.IsCancellationRequested)
        {
            return RequestDeliveryOutcome.Fault;
        }
        catch (Exception abandonmentException) when (!ct.IsCancellationRequested)
        {
            PortiaTelemetry.RecordFault(Activity.Current, abandonmentException);
            PortiaTelemetry.RecordRunnerFault(nameof(QueueRunner), RunnerFaultStage.Cleanup, abandonmentException,
                _logger, recordException: false);
            return RequestDeliveryOutcome.Fault;
        }

        PortiaTelemetry.RecordTerminalDelivery(requestName,
            (invocation ?? TryReadInvocation(queued)).TransportName, _logger);
        return RequestDeliveryOutcome.Terminal;
    }
}
