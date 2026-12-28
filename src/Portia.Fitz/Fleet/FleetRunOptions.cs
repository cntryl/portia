namespace Cntryl.Portia;

/// <summary>Configures a fleet whose workers share a membership selector and fixed partition set.</summary>
public sealed record FleetRunOptions
{
    /// <summary>Gets the dedicated membership selector, shaped lease://realm/area/*.</summary>
    public required string MembershipSelector { get; init; }

    /// <summary>
    ///     Gets the worker ID, or null to generate one UUIDv4 per run. Configure a stable unique value when
    ///     each deployment replica has an identity to preserve its rendezvous placement across reconnects.
    /// </summary>
    public string? WorkerId { get; init; }

    /// <summary>Gets the positive lease TTL, rounded up to seconds; at most 4,294,967 seconds. Defaults to 30 seconds.</summary>
    public TimeSpan LeaseTtl { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the authoritative snapshot reconciliation interval; defaults to one second.</summary>
    public TimeSpan ReconciliationInterval { get; init; } = DefaultReconciliationInterval;

    /// <summary>
    ///     Gets the intervals each worker must stay visible before placement counts it; defaults to two. The
    ///     wait doubles, up to 32 times, for a worker that keeps leaving soon after it arrives. Zero disables settling.
    /// </summary>
    public int MembershipSettleIntervals { get; init; } = 2;

    /// <summary>Gets the intervals peers wait before taking over after a worker disappears; defaults to two. A replacement that arrives in that time settles first. Zero disables the grace period.</summary>
    public int TakeoverGraceIntervals { get; init; } = 2;

    /// <summary>Gets the maximum voluntary partition releases per reconciliation; defaults to 16.</summary>
    public int MaxVoluntaryReleasesPerReconciliation { get; init; } = 16;

    /// <summary>
    ///     Gets the maximum time partition callbacks have to stop after cancellation, whether the partition was
    ///     released, the worker is stopping, or the lease was lost; defaults to 30 seconds. Exceeding the bound is
    ///     a terminal runner failure.
    /// </summary>
    public TimeSpan PartitionStopTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Gets the most partition competitions one reconciliation starts; defaults to 256. Newly assigned
    ///     partitions beyond it start on later reconciliations, so a worker that receives many partitions
    ///     at once does not issue every lease acquisition in one burst.
    /// </summary>
    public int MaxAcquisitionsPerReconciliation { get; init; } = 256;

    /// <summary>Gets the most lease acquisition requests one worker can have in flight. Defaults to four.</summary>
    internal int MaxConcurrentAcquisitions { get; init; } = 4;

    /// <summary>
    ///     Gets the number of tenant-affine shards workloads are owned through; defaults to 256. One lease
    ///     is held per shard, so lease traffic is independent of how many tenants and processors exist.
    ///     Use about 64 for each worker in the largest planned fleet to spread work evenly.
    ///     Every worker and status caller of an application must use the same value; changing it requires
    ///     stopping the whole fleet first. At most 65,536.
    /// </summary>
    public int ShardCount { get; init; } = DefaultShardCount;

    internal const int DefaultShardCount = 256;
    internal const int MaximumShardCount = 65_536;

    internal static readonly TimeSpan DefaultReconciliationInterval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaximumTimerInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    static readonly TimeSpan MaximumLeaseTtl = TimeSpan.FromSeconds(uint.MaxValue / 1000);

    internal ulong TtlSeconds => checked((ulong)Math.Ceiling(LeaseTtl.TotalSeconds));

    internal void Validate(IReadOnlyCollection<string> partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseTtl, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(LeaseTtl, MaximumLeaseTtl);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ReconciliationInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PartitionStopTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAcquisitionsPerReconciliation, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(MembershipSettleIntervals);
        ArgumentOutOfRangeException.ThrowIfNegative(TakeoverGraceIntervals);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxVoluntaryReleasesPerReconciliation, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrentAcquisitions, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(ShardCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ShardCount, MaximumShardCount);
        // Both are waited on with timers, which cannot represent a longer interval.
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ReconciliationInterval, MaximumTimerInterval);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PartitionStopTimeout, MaximumTimerInterval);
        var segments = MembershipSelector?.StartsWith("lease://", StringComparison.Ordinal) == true
            ? MembershipSelector[8..].Split('/')
            : [];

        if (segments.Length != 3 || !IsSegment(segments[0]) || !IsSegment(segments[1]) || segments[2] != "*")
        {
            throw new ArgumentException("Membership selector must be lease://realm/area/*.");
        }


        if (WorkerId is not null && !IsSegment(WorkerId))
        {
            throw new ArgumentException("Worker ID must be a nonblank exact lease resource segment.");
        }

        var prefix = MembershipSelector![..^1];
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var partition in partitions)
        {
            var parts = partition?.StartsWith("lease://", StringComparison.Ordinal) == true
                ? partition[8..].Split('/')
                : [];

            if (parts.Length != 3 || !parts.All(IsSegment))
            {
                throw new ArgumentException(
                    "Partition must be lease://{realm}/{area}/{resource} with exact nonblank segments.",
                    nameof(partitions));
            }


            if (partition!.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw new ArgumentException("Membership must use a dedicated area outside partition routes.",
                    nameof(partitions));
            }

            if (!seen.Add(partition))
            {
                throw new ArgumentException($"Partition '{partition}' appears more than once.", nameof(partitions));
            }
        }
    }

    internal static bool IsSegment(string value) => !string.IsNullOrWhiteSpace(value)
                                                    && IdentityText.IsValid(value)
                                                    && !value.Any(char.IsWhiteSpace) && !value.Contains('/') &&
                                                    !value.Contains('*');
}
