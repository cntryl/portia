using System.Globalization;

namespace Cntryl.Portia;

/// <summary>
///     Owner status endpoints are addressed per workload shard, so a worker registers at most one endpoint
///     per owned shard instead of one per workload. The endpoint checks the requested processor and tenant.
/// </summary>
static class FitzProcessorStatusRoutes
{
    internal const string OwnerUnavailableMessage = "This worker does not own the requested processor.";

    static readonly Uuid NamespaceId = Uuid.Parse("0733e2d0-cd45-4fea-b671-c12f9e06283a", CultureInfo.InvariantCulture);

    internal static RequestRouteValues Values(
        string application,
        WorkloadIdentity workload,
        int shardCount = FleetRunOptions.DefaultShardCount
    ) => Values(application, FitzWorkloadShards.Shard(workload, shardCount));

    static RequestRouteValues Values(string application, int shard) => new(
        Realm: "portia-processors",
        Area: Uuid.CreateVersion5(NamespaceId, application).ToString(),
        Resource: Uuid.CreateVersion5(NamespaceId,
            $"shard\n{shard.ToString(CultureInfo.InvariantCulture)}").ToString());

    internal static RequestRouteValues ReaderValues(string application) =>
        new("portia-processors", Uuid.CreateVersion5(NamespaceId, application).ToString(), "reader");

    internal static string ReaderRoute(string application) => Route(ReaderValues(application));

    internal static string Route(
        string application,
        WorkloadIdentity workload,
        int shardCount = FleetRunOptions.DefaultShardCount
    ) => Route(Values(application, workload, shardCount));

    internal static string Route(string application, int shard) => Route(Values(application, shard));

    static string Route(RequestRouteValues values)
        => $"rpc://{values.Realm}/{values.Area}/{values.Resource}/status";
}
