using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cntryl.Portia;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(TelemetryCompletionTests.AuthorizationProbe))]
[JsonSerializable(typeof(TelemetryCompletionTests.GuardTelemetryProbe))]
[JsonSerializable(typeof(TelemetryCompletionTests.GuardTelemetryStream))]
sealed partial class TelemetryTestJsonContext : JsonSerializerContext;

/// <summary>Adds this assembly's generated metadata to the shared <see cref="TestJson" /> helpers.</summary>
static class TelemetryTestJsonContextRegistration
{
    [ModuleInitializer]
    internal static void Register() => TestJson.Register(TelemetryTestJsonContext.Default);
}
