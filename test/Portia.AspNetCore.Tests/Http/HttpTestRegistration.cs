namespace Cntryl.Portia;

static class HttpTestRegistration
{
    /// <summary>Composes the shared request fixtures with the HTTP fixtures declared in this assembly.</summary>
    public static IServiceCollection AddHttpTests(this IServiceCollection services)
    {
        var portia = services.AddPortia().AddHttp();
        _ = portia.AddCoreTestHandlers();
        _ = portia.AddRequestHandler<HttpGetWidgetHandler>();
        _ = portia.AddRequestHandler<HttpTenantProbeHandler>();
        _ = portia.AddRequestHandler<HttpTenantBodyProbeHandler>();
        _ = portia.AddRequestHandler<HttpCreatePaymentHandler>();
        _ = portia.AddRequestHandler<HttpCreateOrderHandler>();
        _ = portia.AddRequestHandler<HttpSendPingHandler>();
        _ = portia.AddRequestHandler<HttpOptionalBodyHandler>();
        _ = portia.AddRequestHandler<HttpSearchWidgetsHandler>();
        _ = portia.AddRequestHandler<HttpUpdateWidgetHandler>();
        _ = portia.AddRequestHandler<HttpListWidgetsHandler>();
        _ = portia.AddRequestHandler<HttpTenantScopedGetHandler>();
        _ = portia.AddRequestHandler<HttpTenantScopedUpdateHandler>();
        _ = portia.AddRequestHandler<HttpTenantScopedComputedHandler>();
        _ = portia.AddRequestHandler<HttpTenantScopedListHandler>();
        _ = portia.AddRequestHandler<HttpTenantScopedCommandHandler>();
        _ = portia.AddRequestHandler<HttpStallingStreamHandler>();
        return services;
    }
}
