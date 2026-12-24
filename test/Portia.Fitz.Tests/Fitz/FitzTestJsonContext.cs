using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cntryl.Portia;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(TeamCreated))]
[JsonSerializable(typeof(TeamRenamed))]
[JsonSerializable(typeof(FitzRpcConcurrencyIntegrationTests.HoldRpcCall))]
[JsonSerializable(typeof(FitzRpcConcurrencyIntegrationTests.FirstEntryCall))]
[JsonSerializable(typeof(FitzRpcConcurrencyIntegrationTests.SecondEntryCall))]
[JsonSerializable(typeof(FitzRpcConcurrencyIntegrationTests.MiddleCall))]
[JsonSerializable(typeof(FitzRpcConcurrencyIntegrationTests.LeafCall))]
[JsonSerializable(typeof(FitzOutboundCallableRequest))]
[JsonSerializable(typeof(FitzOutboundOnlyRequest))]
[JsonSerializable(typeof(FitzSchemaRolloutTests.RollingValueChanged))]
[JsonSerializable(typeof(FitzSchemaRolloutTests.InstallmentCreditRecordedV1))]
[JsonSerializable(typeof(FitzSchemaRolloutTests.InstallmentCreditRecordedV2))]
sealed partial class FitzTestJsonContext : JsonSerializerContext;

/// <summary>Adds this assembly's generated metadata to the shared <see cref="TestJson" /> helpers.</summary>
static class FitzTestJsonContextRegistration
{
    [ModuleInitializer]
    internal static void Register() => TestJson.Register(FitzTestJsonContext.Default);
}
