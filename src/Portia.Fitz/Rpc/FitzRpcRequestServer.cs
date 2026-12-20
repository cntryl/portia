using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>
///     Receives requests over Fitz RPC and dispatches them through the same <see cref="IRequestBus" />
///     as any other origin — the other half of <see cref="FitzRemoteRequestSender" />. Registration is
///     per request type (mirroring how a handler is registered once per request type), since the
///     result type — needed to serialize the outcome correctly — has to be known at registration time,
///     not recovered from an arbitrary incoming byte payload at dispatch time.
/// </summary>
/// <param name="rpc">The Fitz RPC client.</param>
/// <param name="scopeFactory">Owns application dependencies for each RPC invocation.</param>
/// <param name="catalog">Provides generated request routes.</param>
sealed class FitzRpcRequestServer(
    IRpcClient rpc,
    IServiceScopeFactory scopeFactory,
    RequestTransportCatalog? catalog = null)
{
    internal static RequestError UnexpectedRequestContract { get; } = RequestError.Validation("Unexpected request contract.");

    internal static bool IsSelectedContract<TRequest>(IRequestBase request) where TRequest : IRequestBase =>
        request.GetType() == typeof(TRequest);

    // Resolving the fallback catalog opens a scope and re-reads every generated descriptor, so it
    // happens once for the life of the server even when two registrations race.
    readonly Lazy<RequestTransportCatalog> _catalog = new(() => catalog ?? Compose(scopeFactory),
        LazyThreadSafetyMode.ExecutionAndPublication);

    readonly IRpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
    readonly IServiceScopeFactory _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));

    RequestTransportCatalog Catalog() => _catalog.Value;

    static RequestTransportCatalog Compose(IServiceScopeFactory scopes)
    {
        using var scope = scopes.CreateScope();
        return new RequestTransportCatalog(scope.ServiceProvider.GetServices<RequestTransportRegistration>());
    }

    /// <summary>
    ///     Registers a worker for a no-result request, at the pattern its own
    ///     <see cref="RequestRouteAttribute" /> declares.
    /// </summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A registration that can later unregister the worker.</returns>
    /// <remarks>
    ///     Callers using this provider primitive own the registration prerequisites.
    /// </remarks>
    public ValueTask<RpcWorkerRegistration> RegisterAsync<TRequest>(CancellationToken ct = default)
        where TRequest : IRequest
    {
        var registration = Catalog().Require(typeof(TRequest), RequestTransportId.Callable);
        var pattern = FitzRouting.ResolveRpcWorkerPattern(registration.Route);
        var requestName = registration.Discriminator.Name;

        return new ValueTask<RpcWorkerRegistration>(_rpc.RegisterWorkerAsync(
            pattern,
            async (request, writer, handlerCt) =>
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var requestDeserializer = scope.ServiceProvider.GetRequiredService<IRequestDeserializer>();
                var outcomeSerializer = scope.ServiceProvider.GetRequiredService<IRequestOutcomeSerializer>();
                var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
                var actorValidator = scope.ServiceProvider.GetRequiredService<IRequestActorValidator>();
                var invocation = new RpcInvocation(request.Route) { MessagingSystem = "fitz" };
                DeserializedRequest envelope;

                try
                {
                    envelope = requestDeserializer.DeserializeEnvelope(request.Body);
                }
                catch (OperationCanceledException) when (handlerCt.IsCancellationRequested)
                {
                    using var process = PortiaTelemetry.StartProcess(requestName, invocation, null);
                    PortiaTelemetry.RecordCanceled(process);
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Canceled);
                    throw;
                }
                catch (Exception ex)
                {
                    using var process = PortiaTelemetry.StartProcess(requestName, invocation, null);
                    PortiaTelemetry.RecordFault(process, ex);
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Fault);
                    throw;
                }


                if (!IsSelectedContract<TRequest>(envelope.Request) ||
                    !FitzRouting.MatchesRpcDelivery(registration.Route, request.Route, envelope.Request))
                {
                    var failure = UnexpectedRequestContract;
                    using var process = PortiaTelemetry.StartProcess(requestName, invocation, envelope.TraceContext);

                    try
                    {
                        await writer.SendAsync(outcomeSerializer.SerializeOutcome(Result.Failure(failure)), true,
                            handlerCt).ConfigureAwait(false);
                        PortiaTelemetry.RecordOutcome(process, false, failure);
                        PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Completed);
                    }
                    catch (OperationCanceledException) when (handlerCt.IsCancellationRequested)
                    {
                        PortiaTelemetry.RecordCanceled(process);
                        PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Canceled);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        PortiaTelemetry.RecordFault(process, ex);
                        PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Fault);
                        throw;
                    }


                    return;
                }

                try
                {
                    _ = await RequestDispatch.SendAsync(actorValidator, bus, (TRequest)envelope.Request,
                            envelope.ToDelivery(invocation, scope.ServiceProvider.GetService<TimeProvider>()),
                            async (outcome, token) =>
                            {
                                await writer.SendAsync(outcomeSerializer.SerializeOutcome(outcome), true, token)
                                    .ConfigureAwait(false);
                            }, handlerCt)
                        .ConfigureAwait(false);
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Completed);
                }
                catch (OperationCanceledException) when (handlerCt.IsCancellationRequested)
                {
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Canceled);
                    throw;
                }
                catch
                {
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Fault);
                    throw;
                }
            },
            ct: ct));
    }

    /// <summary>
    ///     Registers a worker for a request that produces a result, at the pattern its own
    ///     <see cref="RequestRouteAttribute" /> declares.
    /// </summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <typeparam name="TOut">The type of the value produced on success.</typeparam>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A registration that can later unregister the worker.</returns>
    /// <remarks>
    ///     Callers using this provider primitive own the registration prerequisites.
    /// </remarks>
    public ValueTask<RpcWorkerRegistration> RegisterAsync<TRequest, TOut>(CancellationToken ct = default)
        where TRequest : IRequest<TOut>
    {
        var declared = Catalog().Require(typeof(TRequest), RequestTransportId.Callable).Route;
        return RegisterAsync<TRequest, TOut>(FitzRouting.ResolveRpcWorkerPattern(declared),
            (request, route) => FitzRouting.MatchesRpcDelivery(declared, route, request) ? null : UnexpectedRequestContract, ct);
    }

    internal ValueTask<RpcWorkerRegistration> RegisterAsync<TRequest, TOut>(
        string pattern,
        Func<TRequest, string, RequestError?>? reject,
        CancellationToken ct
    )
        where TRequest : IRequest<TOut>
    {
        var requestName = Catalog().Require(typeof(TRequest), RequestTransportId.Callable).Discriminator.Name;

        return new ValueTask<RpcWorkerRegistration>(_rpc.RegisterWorkerAsync(
            pattern,
            async (request, writer, handlerCt) =>
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var requestDeserializer = scope.ServiceProvider.GetRequiredService<IRequestDeserializer>();
                var outcomeSerializer = scope.ServiceProvider.GetRequiredService<IRequestOutcomeSerializer>();
                var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
                var actorValidator = scope.ServiceProvider.GetRequiredService<IRequestActorValidator>();
                var invocation = new RpcInvocation(request.Route) { MessagingSystem = "fitz" };
                DeserializedRequest envelope;

                try
                {
                    envelope = requestDeserializer.DeserializeEnvelope(request.Body);
                }
                catch (OperationCanceledException) when (handlerCt.IsCancellationRequested)
                {
                    using var process = PortiaTelemetry.StartProcess(requestName, invocation, null);
                    PortiaTelemetry.RecordCanceled(process);
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Canceled);
                    throw;
                }
                catch (Exception ex)
                {
                    using var process = PortiaTelemetry.StartProcess(requestName, invocation, null);
                    PortiaTelemetry.RecordFault(process, ex);
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Fault);
                    throw;
                }


                var failure = IsSelectedContract<TRequest>(envelope.Request)
                    ? reject?.Invoke((TRequest)envelope.Request, request.Route)
                    : UnexpectedRequestContract;

                if (failure is not null)
                {
                    using var process = PortiaTelemetry.StartProcess(requestName, invocation, envelope.TraceContext);

                    try
                    {
                        await writer.SendAsync(outcomeSerializer.SerializeResult(Result<TOut>.Failure(failure)), true,
                            handlerCt).ConfigureAwait(false);
                        PortiaTelemetry.RecordOutcome(process, false, failure);
                        PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Completed);
                    }
                    catch (OperationCanceledException) when (handlerCt.IsCancellationRequested)
                    {
                        PortiaTelemetry.RecordCanceled(process);
                        PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Canceled);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        PortiaTelemetry.RecordFault(process, ex);
                        PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Fault);
                        throw;
                    }


                    return;
                }

                try
                {
                    _ = await RequestDispatch.SendAsync(actorValidator, bus, (TRequest)envelope.Request,
                            envelope.ToDelivery(invocation, scope.ServiceProvider.GetService<TimeProvider>()),
                            async (outcome, token) =>
                            {
                                await writer.SendAsync(outcomeSerializer.SerializeResult(outcome), true, token)
                                    .ConfigureAwait(false);
                            }, handlerCt)
                        .ConfigureAwait(false);
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Completed);
                }
                catch (OperationCanceledException) when (handlerCt.IsCancellationRequested)
                {
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Canceled);
                    throw;
                }
                catch
                {
                    PortiaTelemetry.RecordDelivery(requestName, "rpc", RequestDeliveryOutcome.Fault);
                    throw;
                }
            },
            ct: ct));
    }
}
