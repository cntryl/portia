using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cntryl.Portia;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(FitzProjectionSourceReceipt))]
[JsonSerializable(typeof(FitzProjectionVersionManifest))]
[JsonSerializable(typeof(FitzProjectionGenerationFence))]
[JsonSerializable(typeof(AdmissionHint))]
[JsonSerializable(typeof(RequestMetadata))]
[JsonSerializable(typeof(RequestError))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(FitzScheduledRequestEnvelope))]
[JsonSerializable(typeof(FitzTenantDirectorySnapshotManifest))]
[JsonSerializable(typeof(OperationalProcessorState))]
[JsonSerializable(typeof(OperationalTarget))]
[JsonSerializable(typeof(FitzBlockDelivery))]
sealed partial class FitzJsonContext : JsonSerializerContext;
