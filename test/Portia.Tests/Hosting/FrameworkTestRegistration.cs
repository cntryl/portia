namespace Cntryl.Portia;

static class FrameworkTestRegistration
{
    public static IServiceCollection AddFrameworkTests(this IServiceCollection services)
    {
        var portia = services.AddPortia();
        _ = portia.AddFrameworkTestHandlers().AddCoreTestHandlers();
        return services;
    }

    /// <summary>Registers the handlers declared in this assembly; the shared ones come from Portia.Core.Support.</summary>
    public static PortiaBuilder AddFrameworkTestHandlers(this PortiaBuilder portia)
    {
        _ = portia.AddHttp();
        _ = portia.AddRequestHandler<GuardedActionHandler>();
        _ = portia.AddRequestHandler<GuardedQueryHandler>();
        _ = portia.AddRequestHandler<GetOrderHandler>();
        _ = portia.AddRequestHandler<AuthorizedActionHandler>();
        _ = portia.AddRequestHandler<GuardedAndAuthorizedActionHandler>();
        _ = portia.AddRequestHandler<AllocationProbeActionHandler>();
        _ = portia.AddRequestHandler<AllocationProbeQueryHandler>();
        _ = portia.AddRequestHandler<CustomTransportRequestHandler>();
        _ = portia.AddRequestHandler<RunnerFaultVisibilityTests.RunnerFaultActionHandler>();
        _ = portia.AddRequestHandler<QueueRunnerTests.InvalidChangeValueHandler>();
        _ = portia.AddRequestAuthorizer<AuthorizedActionAuthorizer>();
        _ = portia.AddRequestAuthorizer<RecordingGuardedAndAuthorizedActionAuthorizer>();
        _ = AddOrderedBehavior<ChangeValuePipelineBehavior>(portia, 10);
        return portia;
    }
    static PortiaBuilder AddOrderedBehavior<T>(PortiaBuilder portia, int order) where T : class
    {
        Func<int, PortiaBuilder> register = portia.AddRequestPipelineBehavior<T>;
        return register(order);
    }
}
