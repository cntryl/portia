using System.Text.Json.Serialization;
using App;
using App_A;
using PortiaSmoke.Contracts;

namespace Cntryl.Portia.Consumer;

[JsonSerializable(typeof(FirstPayload))]
[JsonSerializable(typeof(SecondPayload))]
[JsonSerializable(typeof(SmokeExternalRequest))]
sealed partial class SmokeNativeJsonContext : JsonSerializerContext;
