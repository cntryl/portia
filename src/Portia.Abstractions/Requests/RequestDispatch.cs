using System.Diagnostics;
using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>
///     The outcome of re-validating an actor token and conditionally dispatching a result-bearing request.
/// </summary>
/// <typeparam name="TOut">The request result type.</typeparam>
/// <param name="Outcome">The validation failure or request-bus outcome.</param>
/// <param name="WasDispatched">Whether actor validation succeeded and the bus was invoked.</param>
public readonly record struct RequestDispatchOutcome<TOut>(Result<TOut> Outcome, bool WasDispatched);

/// <summary>
///     Shares actor re-validation and request-bus dispatch across every inbound transport while
///     keeping the validator and bus as explicit abstractions supplied by the adapter.
/// </summary>
public static class RequestDispatch
{
    /// <summary>Re-validates and dispatches a request with propagated W3C trace context.</summary>
    /// <param name="actorValidator">The transport-boundary actor-token validator.</param>
    /// <param name="bus">The request bus that executes validated requests.</param>
    /// <param name="request">The deserialized request.</param>
    /// <param name="delivery">The transport's facts about this delivery.</param>
    /// <param name="ct">Cancels actor validation and dispatch.</param>
    /// <returns>The validation or dispatch outcome and whether the bus was invoked.</returns>
    /// <remarks>
    ///     Creates one consumer activity. The invocation explicitly declares whether propagated
    ///     context starts a linked root or is used as the parent.
    /// </remarks>
    public static ValueTask<RequestDispatchOutcome> SendAsync(
        IRequestActorValidator actorValidator,
        IRequestBus bus,
        IRequest request,
        RequestDelivery delivery,
        CancellationToken ct = default
    ) => SendAsync(actorValidator, bus, request, delivery, null, ct);

    internal static async ValueTask<RequestDispatchOutcome> SendAsync(
        IRequestActorValidator actorValidator,
        IRequestBus bus,
        IRequest request,
        RequestDelivery delivery,
        Func<Result, CancellationToken, ValueTask>? complete,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(actorValidator);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(delivery);

        using var process = StartProcess(delivery);
        return await SendInProcessAsync(actorValidator, bus, request, delivery, process, ct, complete)
            .ConfigureAwait(false);
    }

    // Delivery runners own this existing activity through disposition and cleanup logging.
    // Public dispatch still owns and disposes its own process, with no additional spans.
    internal static async ValueTask<RequestDispatchOutcome> SendInProcessAsync(
        IRequestActorValidator actorValidator,
        IRequestBus bus,
        IRequest request,
        RequestDelivery delivery,
        Activity? process,
        CancellationToken ct,
        Func<Result, CancellationToken, ValueTask>? complete = null
    )
    {
        try
        {
            var actorResult = await actorValidator.ValidateAsync(delivery.ActorToken, ct).ConfigureAwait(false);

            if (!actorResult.IsSuccess)
            {
                var rejected = Result.Failure(actorResult.Error);

                if (complete is not null)
                {
                    await complete(rejected, ct).ConfigureAwait(false);
                }


                PortiaTelemetry.RecordOutcome(process, false, rejected.Error);
                return new RequestDispatchOutcome(rejected, false);
            }


            var outcome = await bus.DispatchAsync(request, Context(Actor(actorResult, actorValidator), delivery), ct)
                .ConfigureAwait(false);

            if (complete is not null)
            {
                await complete(outcome, ct).ConfigureAwait(false);
            }


            PortiaTelemetry.RecordOutcome(process, outcome.IsSuccess, outcome.Error);
            return new RequestDispatchOutcome(outcome, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            PortiaTelemetry.RecordCanceled(process);
            throw;
        }
        catch (Exception ex)
        {
            PortiaTelemetry.RecordFault(process, ex);
            throw;
        }
    }

    /// <summary>Re-validates and dispatches a result-bearing request with propagated W3C trace context.</summary>
    /// <typeparam name="TOut">The successful result value type.</typeparam>
    /// <param name="actorValidator">The transport-boundary actor-token validator.</param>
    /// <param name="bus">The request bus that executes validated requests.</param>
    /// <param name="request">The deserialized result-bearing request.</param>
    /// <param name="delivery">The transport's facts about this delivery.</param>
    /// <param name="ct">Cancels actor validation and dispatch.</param>
    /// <returns>The validation or dispatch outcome and whether the bus was invoked.</returns>
    /// <remarks>
    ///     Creates one consumer activity. The invocation explicitly declares whether propagated
    ///     context starts a linked root or is used as the parent.
    /// </remarks>
    public static ValueTask<RequestDispatchOutcome<TOut>> SendAsync<TOut>(
        IRequestActorValidator actorValidator,
        IRequestBus bus,
        IRequest<TOut> request,
        RequestDelivery delivery,
        CancellationToken ct = default
    ) => SendAsync(actorValidator, bus, request, delivery, null, ct);

    internal static async ValueTask<RequestDispatchOutcome<TOut>> SendAsync<TOut>(
        IRequestActorValidator actorValidator,
        IRequestBus bus,
        IRequest<TOut> request,
        RequestDelivery delivery,
        Func<Result<TOut>, CancellationToken, ValueTask>? complete,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(actorValidator);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(delivery);

        using var process = StartProcess(delivery);

        try
        {
            var actorResult = await actorValidator.ValidateAsync(delivery.ActorToken, ct).ConfigureAwait(false);

            if (!actorResult.IsSuccess)
            {
                var rejected = Result<TOut>.Failure(actorResult.Error);

                if (complete is not null)
                {
                    await complete(rejected, ct).ConfigureAwait(false);
                }


                PortiaTelemetry.RecordOutcome(process, false, rejected.Error);
                return new RequestDispatchOutcome<TOut>(rejected, false);
            }


            var outcome = await bus.DispatchAsync(request, Context(Actor(actorResult, actorValidator), delivery), ct)
                .ConfigureAwait(false);

            if (complete is not null)
            {
                await complete(outcome, ct).ConfigureAwait(false);
            }


            PortiaTelemetry.RecordOutcome(process, outcome.IsSuccess, outcome.Error);
            return new RequestDispatchOutcome<TOut>(outcome, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            PortiaTelemetry.RecordCanceled(process);
            throw;
        }
        catch (Exception ex)
        {
            PortiaTelemetry.RecordFault(process, ex);
            throw;
        }
    }

    static Activity? StartProcess(RequestDelivery delivery) => PortiaTelemetry.StartProcess(
        delivery.Name, delivery.Invocation, delivery.TraceContext);

    static RequestDispatchContext Context(ClaimsPrincipal actor, RequestDelivery delivery) =>
        new RequestDispatchContext(actor, delivery.Invocation, delivery.Metadata, delivery.TimeProvider)
            .WithValidatedTransportCredential(delivery.ActorToken);

    // Result<T> makes no non-null promise about a successful value — T is unconstrained, so
    // Result<T>.Success(null) is representable. The validator's contract does promise a principal
    // here, so an implementation that breaks it gets a named failure instead of a null reference
    // surfacing later inside dispatch.
    static ClaimsPrincipal Actor(
        Result<ClaimsPrincipal> validated,
        IRequestActorValidator validator
    ) => validated.Value ?? throw new InvalidOperationException(
        $"Portia actor validator '{validator.GetType().FullName}' returned a successful result with no principal.");
}
