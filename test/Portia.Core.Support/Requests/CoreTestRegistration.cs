namespace Cntryl.Portia;

/// <summary>Registers the request handlers declared by this library, the way an application composes its own.</summary>
public static class CoreTestRegistration
{
    public static PortiaBuilder AddCoreTestHandlers(this PortiaBuilder portia)
    {
        ArgumentNullException.ThrowIfNull(portia);

        _ = portia.AddRequestHandler<RpcGetValueHandler>();
        _ = portia.AddRequestHandler<RpcChangeValueHandler>();
        _ = portia.AddRequestHandler<TelemetrySuccessActionHandler>();
        _ = portia.AddRequestHandler<TelemetryFailureActionHandler>();
        _ = portia.AddRequestHandler<TelemetryGuardedActionHandler>();
        _ = portia.AddRequestHandler<TelemetrySequenceHandler>();
        _ = portia.AddRequestHandler<TelemetryGuardedSequenceHandler>();
        _ = portia.AddRequestHandler<NoWorkerRegisteredPingHandler>();
        _ = portia.AddRequestHandler<GuardedSequenceHandler>();
        _ = portia.AddRequestHandler<ChangeValueHandler>();
        _ = portia.AddRequestHandler<GetValueHandler>();
        _ = portia.AddRequestHandler<HttpGuardedActionHandler>();
        _ = portia.AddRequestHandler<HttpGuardedQueueActionHandler>();
        _ = portia.AddRequestHandler<UniversalActionHandler>();
        return portia;
    }
}
