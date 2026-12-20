using System.Text.Json.Serialization;

namespace Cntryl.Portia;

sealed record FitzScheduledRequestEnvelope(
    int Version,
    string SystemSubject,
    string SystemIssuer,
    byte[] RequestEnvelope)
{
    internal const int QueueVersion = 2;
    internal const int SingleRecipient = 0;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? QueueDeliveryMode { get; init; }
}
