using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Cntryl.Portia;

/// <summary>
///     Tenant-affine placement of workloads onto a fixed set of shards. Every per-tenant workload of a
///     tenant shares one shard, so a tenant's processors move between workers together; a global
///     workload is placed by its name. Placement depends only on the identity and the shard count.
/// </summary>
static class FitzWorkloadShards
{
    internal static int Shard(WorkloadIdentity identity, int shardCount)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return identity.Tenant is { } tenant
            ? Shard(tenant, shardCount)
            : Shard("global\n" + identity.Name, shardCount);
    }

    internal static int Shard(TenantId tenant, int shardCount) => Shard("tenant\n" + tenant.Value, shardCount);

    static int Shard(string key, int shardCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(shardCount, 1);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(Encoding.UTF8.GetBytes(key), hash);
        return (int)(BinaryPrimitives.ReadUInt32LittleEndian(hash) % (uint)shardCount);
    }

    /// <summary>The lease route of one shard, beside the fleet's membership area.</summary>
    internal static string Route(FleetRunOptions options, int shard)
    {
        var membership = options.MembershipSelector[8..].Split('/');
        return $"lease://{membership[0]}/{membership[1]}-shards/{shard.ToString(CultureInfo.InvariantCulture)}";
    }

    internal static string Route(FleetRunOptions options, WorkloadIdentity identity) =>
        Route(options, Shard(identity, options.ShardCount));
}
