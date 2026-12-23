using Microsoft.Extensions.Configuration;

namespace Cntryl.Portia;

sealed class ProcessorStatusAuthorizer(IConfiguration? configuration = null)
    : IRequestAuthorizer<IProcessorStatusRequest>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<IProcessorStatusRequest> context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Authorize(context, configuration));
    }

    static Result Authorize(IRequestContext<IProcessorStatusRequest> context, IConfiguration? configuration)
    {
        var actor = context.Actor;

        if (!ActorAttribution.TryFromAuthenticatedPrincipal(actor, out _))
            return RequestError.Unauthorized("Processor status requires one unambiguous authenticated actor.");

        if (!SystemOperatorAuthorization.IsAdministrator(actor, configuration))
            return RequestError.Forbidden("Processor status requires the configured system administrator role.");

        if (context.Request.Tenant is { } tenant && !TenantId.TryParse(tenant, null, out _))
            return RequestError.Validation("Processor status requires a valid tenant identity.");

        return Result.Success;
    }
}
