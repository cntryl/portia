using System.Text.Json.Serialization;

namespace Cntryl.Portia;

// One atomic worker sample shared with the Docker qualification.
readonly record struct FleetObservation(
    bool Started,
    long Grants,
    long Active,
    long Ready,
    long ReadyStarts,
    long Bootstraps,
    long CompletedSchedules,
    long SkippedSchedules,
    long LostSchedules,
    bool Pressured,
    long MemoryLimit,
    long MemoryInUse,
    int Target,
    int Maximum,
    bool MemoryLimited,
    int IncompleteBootstraps,
    long LeaseReleases,
    long LeaseLosses,
    string? AdmissionReason = null,
    long PeakMemoryBytes = 0,
    long OomEvents = 0)
{
    internal bool Recovered => Started && !Pressured && !MemoryLimited && Target == Maximum;
}

[JsonSerializable(typeof(FleetObservation))]
sealed partial class FleetObservationJson : JsonSerializerContext;
