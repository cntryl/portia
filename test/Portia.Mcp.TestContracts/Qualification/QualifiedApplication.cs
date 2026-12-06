using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia.Mcp.TestContracts;

public static class QualifiedApplication
{
    public static PortiaBuilder Add(IServiceCollection services)
    {
        _ = services.AddSingleton<QualifiedObservations>().AddScoped<QualifiedScope>().AddScoped<QualifiedWaitScope>();
        services.TryAddScoped<IDomainEventReader>(static provider => provider.GetRequiredService<IEventStore>());
        return services.AddPortia().AddRequestHandler<QualifiedChangeHandler>()
            .AddRequestHandler<QualifiedReadHandler>()
            .AddRequestAuthorizer<QualifiedChangeAuthorizer>().AddRequestAuthorizer<QualifiedReadAuthorizer>()
            .AddRequestGuard<QualifiedGuard>().AddRequestPipelineBehavior<QualifiedBehavior>()
            .AddEvent<QualifiedChanged>();
    }
}
