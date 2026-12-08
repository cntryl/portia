namespace Cntryl.Portia;

/// <summary>Creates the shared test request bus with the handlers and authorizers declared in this assembly.</summary>
static class PortiaTestBus
{
    public static TestRequestBus Create(
        ChangeValueHandler? changeValueHandler = null,
        GuardedActionHandler? guardedActionHandler = null,
        AuthorizedActionHandler? authorizedActionHandler = null,
        AuthorizedActionAuthorizer? authorizedActionAuthorizer = null,
        GuardedSequenceHandler? guardedSequenceHandler = null,
        GuardedAndAuthorizedActionHandler? guardedAndAuthorizedActionHandler = null,
        RecordingGuardedAndAuthorizedActionAuthorizer? guardedAndAuthorizedActionAuthorizer = null,
        GuardedQueryHandler? guardedQueryHandler = null,
        GetOrderHandler? getOrderHandler = null,
        QueueRunnerTests.InvalidChangeValueHandler? invalidChangeValueHandler = null,
        RunnerFaultVisibilityTests.RunnerFaultActionHandler? runnerFaultActionHandler = null,
        RpcChangeValueHandler? rpcChangeValueHandler = null,
        UniversalActionHandler? universalActionHandler = null,
        TelemetryFailureActionHandler? telemetryFailureActionHandler = null,
        IPermissionEvaluator? permissionEvaluator = null,
        IRequestActorValidator? actorValidator = null
    ) => TestRequestBus.Create(changeValueHandler: changeValueHandler, guardedSequenceHandler: guardedSequenceHandler,
        rpcChangeValueHandler: rpcChangeValueHandler, universalActionHandler: universalActionHandler,
        telemetryFailureActionHandler: telemetryFailureActionHandler, permissionEvaluator: permissionEvaluator,
        actorValidator: actorValidator, register: portia => portia.AddFrameworkTestHandlers(),
        configure: services =>
        {
            Override(services, guardedActionHandler);
            Override(services, authorizedActionHandler);
            Override(services, authorizedActionAuthorizer);
            Override(services, guardedAndAuthorizedActionHandler);
            Override(services, guardedAndAuthorizedActionAuthorizer);
            Override(services, guardedQueryHandler);
            Override(services, getOrderHandler);
            Override(services, invalidChangeValueHandler);
            Override(services, runnerFaultActionHandler);
        });

    static void Override<T>(IServiceCollection services, T? instance) where T : class
    {
        if (instance is not null)
            _ = services.AddSingleton(instance);
    }
}
