using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

public static partial class PortiaHttpBinding
{
    /// <summary>Applies the host startup gate to a generated HTTP endpoint.</summary>
    public static void ApplyStartupAdmission(IEndpointConventionBuilder builder) => builder.Finally(ApplyStartupAdmission);

    static void ApplyStartupAdmission(EndpointBuilder endpoint)
    {
        if (endpoint.RequestDelegate is not { } next)
            return;

        var startup = endpoint.ApplicationServices.GetRequiredService<PortiaDependencyStartup>();
        endpoint.RequestDelegate = context =>
        {
            if (startup.IsAcceptingHttpWork)
                return next(context);

            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        };
    }
}
