namespace Cntryl.Portia;

/// <summary>
///     Owns a scope using the same generated registrations as applications, with optional test overrides.
///     A test project composes its own handlers through <c>register</c> and <c>configure</c>.
/// </summary>
public sealed class TestRequestBus : IDisposable
{
    readonly ServiceProvider _provider;
    readonly IServiceScope _scope;

    TestRequestBus(ServiceProvider provider)
    {
        _provider = provider;
        _scope = provider.CreateScope();
        Bus = _scope.ServiceProvider.GetRequiredService<IRequestBus>();
    }

    public IRequestBus Bus { get; }

    public IServiceScopeFactory ScopeFactory => _provider.GetRequiredService<IServiceScopeFactory>();

    public void Dispose()
    {
        _scope.Dispose();
        _provider.Dispose();
    }

    /// <param name="register">Adds the calling project's own handlers and authorizers to the shared composition.</param>
    /// <param name="configure">Replaces or adds services after registration, such as handler instances a test inspects.</param>
    public static TestRequestBus Create(
        ChangeValueHandler? changeValueHandler = null,
        GetValueHandler? getValueHandler = null,
        RpcGetValueHandler? rpcGetValueHandler = null,
        RpcChangeValueHandler? rpcChangeValueHandler = null,
        UniversalActionHandler? universalActionHandler = null,
        GuardedSequenceHandler? guardedSequenceHandler = null,
        TelemetrySuccessActionHandler? telemetrySuccessActionHandler = null,
        TelemetryFailureActionHandler? telemetryFailureActionHandler = null,
        TelemetryGuardedActionHandler? telemetryGuardedActionHandler = null,
        TelemetrySequenceHandler? telemetrySequenceHandler = null,
        HttpGuardedActionHandler? httpGuardedActionHandler = null,
        NoWorkerRegisteredPingHandler? noWorkerRegisteredPingHandler = null,
        IPermissionEvaluator? permissionEvaluator = null,
        IRequestActorValidator? actorValidator = null,
        Action<PortiaBuilder>? register = null,
        Action<IServiceCollection>? configure = null
    )
    {
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        _ = portia.AddCoreTestHandlers();
        register?.Invoke(portia);
        _ = services.AddSingleton(actorValidator ?? new AlwaysValidActorValidator());
        var serializer = TestJson.Serializer(typeof(RpcGetValue), typeof(RpcChangeValue), typeof(UniversalAction),
            typeof(NoWorkerRegisteredPing));
        _ = services.AddSingleton<IRequestDeserializer>(serializer);
        _ = services.AddSingleton<IRequestOutcomeSerializer>(serializer);
        _ = services.AddSingleton(permissionEvaluator ?? TestPermissionEvaluator.AllowAll());

        Override(services, changeValueHandler);
        Override(services, getValueHandler);
        Override(services, rpcGetValueHandler);
        Override(services, rpcChangeValueHandler);
        Override(services, universalActionHandler);
        Override(services, guardedSequenceHandler);
        Override(services, telemetrySuccessActionHandler);
        Override(services, telemetryFailureActionHandler);
        Override(services, telemetryGuardedActionHandler);
        Override(services, telemetrySequenceHandler);
        Override(services, httpGuardedActionHandler);
        Override(services, noWorkerRegisteredPingHandler);
        configure?.Invoke(services);

        return new TestRequestBus(services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }));
    }

    static void Override<T>(IServiceCollection services, T? instance) where T : class
    {
        if (instance is not null)
            _ = services.AddSingleton(instance);
    }
}
