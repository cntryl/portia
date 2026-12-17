using System.Text.Json.Serialization;

namespace Cntryl.Portia;

sealed record FitzScheduledRequestEnvelope(
    int Version,
    string SystemSubject,
    string SystemIssuer,
    byte[] RequestEnvelope)
{
    internal const int DirectVersion = 1;
    internal const int QueueVersion = 2;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RequestScheduleDeliveryMode? QueueDeliveryMode { get; init; }
}
