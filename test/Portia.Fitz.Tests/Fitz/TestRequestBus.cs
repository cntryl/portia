using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Owns a scope using the same generated registrations as applications, with optional test overrides for the RPC and queue handlers the Fitz tests drive.</summary>
sealed class TestRequestBus : IDisposable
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

    public static TestRequestBus Create(
        RpcGetValueHandler? rpcGetValueHandler = null,
        RpcChangeValueHandler? rpcChangeValueHandler = null,
        UniversalActionHandler? universalActionHandler = null,
        NoWorkerRegisteredPingHandler? noWorkerRegisteredPingHandler = null,
        IPermissionEvaluator? permissionEvaluator = null,
        IRequestActorValidator? actorValidator = null
    )
    {
        var services = new ServiceCollection();
        _ = services.AddFitzTests();
        _ = services.AddSingleton(actorValidator ?? new PassActorValidator());
        var serializer = TestJson.Serializer(typeof(RpcGetValue), typeof(RpcChangeValue), typeof(UniversalAction),
            typeof(NoWorkerRegisteredPing));
        _ = services.AddSingleton<IRequestDeserializer>(serializer);
        _ = services.AddSingleton<IRequestOutcomeSerializer>(serializer);
        _ = services.AddSingleton(permissionEvaluator ?? TestPermissionEvaluator.AllowAll());

        if (rpcGetValueHandler is not null)
            _ = services.AddSingleton(rpcGetValueHandler);

        if (rpcChangeValueHandler is not null)
            _ = services.AddSingleton(rpcChangeValueHandler);

        if (universalActionHandler is not null)
            _ = services.AddSingleton(universalActionHandler);

        if (noWorkerRegisteredPingHandler is not null)
            _ = services.AddSingleton(noWorkerRegisteredPingHandler);

        return new TestRequestBus(services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }));
    }

    sealed class PassActorValidator : IRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string? token, CancellationToken ct = default)
            => ValueTask.FromResult(Result<ClaimsPrincipal>.Success(RequestActor.System));
    }
}
