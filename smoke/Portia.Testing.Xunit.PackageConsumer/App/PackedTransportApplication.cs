using System;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Portia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Example.App;

static class PackedTransportApplication
{
    internal const string TenantName = "packed-transports";
    internal const string Writer = "packed-writer";
    internal const string Reader = "packed-reader";
    internal const string Scheduler = "packed-scheduler";

    internal static async Task RunAsync(string[] args, string role)
    {
        var builder = Host.CreateApplicationBuilder(args);
        _ = builder.Services.AddSingleton(new PackedDeliveries(role));
        _ = builder.Services.AddSingleton<IActorTenantResolver>(new ClaimTenantResolver("tenant_id"));
        _ = builder.Services.AddScoped<IRequestActorValidator, PackedUserValidator>();
        _ = builder.Services.AddScoped<IScheduledRequestActorValidator, PackedScheduleValidator>();
        _ = builder.Services.AddScoped<IScheduledRequestQueueHandoff, PackedQueueHandoff>();
        var portia = builder.Services.AddPortia().RequireAuthorization()
            .AddRequestAuthorizer<TenantRequestAuthorizer>(AuthorizationStage.Principal)
            .AddRequestAuthorizer<PackedTransportAuthorizer>()
            .AddRequestHandler<PackedRpcHandler>()
            .AddRequestHandler<PackedWorkHandler>()
            .AddFitz(builder.Configuration.GetSection("Fitz"));

        if (role != "producer")
            _ = portia.AddWorkers();

        using var host = builder.Build();
        await host.RunAsync();
    }

    sealed class PackedUserValidator : IRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string? token, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            if (token == Scheduler)
                return ValueTask.FromResult(Result<ClaimsPrincipal>.Success(RequestActor.CreateSystem(Scheduler)));

            if (token is not (Writer or Reader))
                return ValueTask.FromResult(Result<ClaimsPrincipal>.Failure(new RequestError(RequestErrorKind.Unauthorized, "Unknown fixture actor.")));

            var identity = new ClaimsIdentity(
                [new Claim("sub", token, ClaimValueTypes.String, TenantName), new Claim("tenant_id", TenantName),
                    new Claim(ClaimTypes.Role, token)], "fixture");
            return ValueTask.FromResult(Result<ClaimsPrincipal>.Success(new ClaimsPrincipal(identity)));
        }
    }

    sealed class PackedScheduleValidator : IScheduledRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string route, string subject, string issuer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(route.StartsWith("schedule://packed-transports/typed/work/", StringComparison.Ordinal)
                    && subject == Scheduler && issuer == "Portia"
                ? Result<ClaimsPrincipal>.Success(RequestActor.CreateSystem(subject, issuer))
                : Result<ClaimsPrincipal>.Failure(RequestError.Forbidden("Unknown fixture schedule.")));
        }
    }

    sealed class PackedQueueHandoff(IRequestQueuePublisher queue) : IScheduledRequestQueueHandoff
    {
        public ValueTask EnqueueAsync(ScheduledRequestQueueDelivery delivery, CancellationToken ct)
        {
            if (delivery.Request is not PackedWork work || !RequestActor.IsSystem(delivery.Actor))
                throw new InvalidOperationException("The fixture handoff did not receive its approved scheduled work.");

            return queue.EnqueueAsync(work, delivery.RouteValues, Scheduler, delivery.Metadata, ct);
        }
    }
}

[Discriminator("packed.transports.rpc")]
[RequestRoute(PackedTransportApplication.TenantName, "typed", "rpc", "run")]
sealed record PackedRpc(TenantId Tenant, Uuid RequestId) : IRequest<PackedDelivery>, ITenantRequest, IIdentifiedRequest, ICallable;

[Discriminator("packed.transports.work")]
[RequestRoute(PackedTransportApplication.TenantName, "typed", "work", "*")]
sealed record PackedWork(TenantId Tenant, Uuid RequestId) : IRequest, ITenantRequest, IIdentifiedRequest, IQueuable, INotifiable, ISchedulable;

sealed record PackedDelivery(string Host, string Transport, string Tenant, ActorAttribution Actor,
    Uuid RequestId, Uuid CorrelationId, Uuid? CausationId);

sealed class PackedDeliveries(string host)
{
    readonly ConcurrentQueue<PackedDelivery> _history = new();

    internal PackedDelivery[] Snapshot() => _history.ToArray();

    internal PackedDelivery Record(TenantId tenant, IRequestContext context)
    {
        if (!ActorAttribution.TryFromAuthenticatedPrincipal(context.Actor, out var actor))
            throw new InvalidOperationException("The fixture handler did not receive an issued actor.");

        var delivery = new PackedDelivery(host, context.Invocation.GetType().Name, tenant.Value, actor,
            context.RequestId, context.CorrelationId, context.CausationId);
        _history.Enqueue(delivery);
        return delivery;
    }
}

sealed class PackedTransportAuthorizer : IRequestAuthorizer<PackedRpc>, IRequestAuthorizer<PackedWork>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<PackedRpc> context, CancellationToken ct) =>
        AuthorizeAsync(context.Actor);

    public ValueTask<Result> AuthorizeAsync(IRequestContext<PackedWork> context, CancellationToken ct) =>
        AuthorizeAsync(context.Actor);

    static ValueTask<Result> AuthorizeAsync(ClaimsPrincipal actor) =>
        ValueTask.FromResult(RequestActor.IsSystem(actor) || actor.IsInRole(PackedTransportApplication.Writer)
            ? Result.Success
            : Result.Failure(RequestError.Forbidden("The fixture actor cannot execute work.")));
}

sealed class PackedRpcHandler(PackedDeliveries received) : IRequestHandler<PackedRpc, PackedDelivery>
{
    public ValueTask<Result<PackedDelivery>> HandleAsync(IRequestContext<PackedRpc> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<PackedDelivery>.Success(received.Record(context.Request.Tenant, context)));
}

sealed class PackedWorkHandler(PackedDeliveries received) : IRequestHandler<PackedWork>
{
    public ValueTask<Result> HandleAsync(IRequestContext<PackedWork> context, CancellationToken ct)
    {
        _ = received.Record(context.Request.Tenant, context);
        return ValueTask.FromResult(Result.Success);
    }
}
