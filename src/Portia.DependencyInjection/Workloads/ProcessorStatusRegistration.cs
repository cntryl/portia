using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia;

static class ProcessorStatusRegistration
{
    static readonly object Identity = new();

    internal static void Add(PortiaBuilder builder) => builder.AddGeneratedRegistrations(Identity, static application =>
    {
        application.Services.TryAddSingleton<ProcessorRuntimeStatusRegistry>();
        application.Services.TryAddSingleton<ScheduleRuntimeStatusRegistry>();
        _ = application.AddGeneratedHandler(
            new RequestRegistration<GetProcessorStatus, ProcessorStatusHandler, ProcessorStatus>());
        _ = application.AddRequestActorPolicy<IProcessorStatusRequest>(RequestActorPolicy.Authenticated);
        _ = application.AddGeneratedAuthorizer(
            new RequestAuthorizerRegistration<IProcessorStatusRequest, ProcessorStatusAuthorizer>(AuthorizationStage
                .Principal));
        _ = application.AddGeneratedRequest(new RequestTransportRegistration(typeof(GetProcessorStatus),
            [RequestTransportId.Callable], new RequestRouteAttribute("*", "*", "*", "status"),
            new DiscriminatorAttribute("portia.processor_status", 1),
            static (registrar, ct) => registrar.RegisterAsync<GetProcessorStatus, ProcessorStatus>(ct),
            typeof(ProcessorStatus)));
        _ = application.AddJsonContext(static options => new ProcessorStatusJsonContext(options));
    });
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(GetProcessorStatus))]
[JsonSerializable(typeof(ProcessorStatus))]
sealed partial class ProcessorStatusJsonContext : JsonSerializerContext;
