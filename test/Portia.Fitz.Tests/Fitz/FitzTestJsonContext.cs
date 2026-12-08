using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cntryl.Portia;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(UniversalAction))]
[JsonSerializable(typeof(WidgetNamed))]
[JsonSerializable(typeof(WidgetRenamed))]
[JsonSerializable(typeof(NoWorkerRegisteredPing))]
[JsonSerializable(typeof(RpcChangeValue))]
[JsonSerializable(typeof(RpcGetValue))]
[JsonSerializable(typeof(IdentifiedCommand))]
[JsonSerializable(typeof(TeamCreated))]
[JsonSerializable(typeof(TeamRenamed))]
[JsonSerializable(typeof(ConformanceEvent))]
[JsonSerializable(typeof(FitzHostedRequest))]
[JsonSerializable(typeof(FitzOutboundCallableRequest))]
[JsonSerializable(typeof(FitzOutboundOnlyRequest))]
[JsonSerializable(typeof(RoutingProbe))]
[JsonSerializable(typeof(ValueChanged))]
[JsonSerializable(typeof(ValueIncremented))]
[JsonSerializable(typeof(UserCreated))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(Uuid))]
sealed partial class FitzTestJsonContext : JsonSerializerContext;
