namespace Cntryl.Portia;

static class FitzTestRegistration
{
    public static IServiceCollection AddFitzTests(this IServiceCollection services)
    {
        var portia = services.AddPortia();
        _ = portia.AddRequestHandler<RpcGetValueHandler>();
        _ = portia.AddRequestHandler<RpcChangeValueHandler>();
        _ = portia.AddRequestHandler<NoWorkerRegisteredPingHandler>();
        _ = portia.AddRequestHandler<UniversalActionHandler>();
        return services;
    }
}
