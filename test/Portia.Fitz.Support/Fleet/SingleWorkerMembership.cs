namespace Cntryl.Portia;

public sealed class SingleWorkerMembership : IFleetMembership
{
    public Task RunAsync(
        FleetRunOptions options,
        Func<ILeaseInventoryObserver, CancellationToken, Task> callback,
        CancellationToken ct = default
    )
        => callback(new Observer(options), ct);

    public static FleetRunOptions Options(TimeSpan ttl) =>
        new()
        {
            MembershipSelector = "lease://portia/members/*",
            LeaseTtl = ttl,
            MembershipSettleIntervals = 0,
            TakeoverGraceIntervals = 0
        };

    sealed class Observer(FleetRunOptions options) : ILeaseInventoryObserver
    {
        public bool IsReady => true;

        public IReadOnlyDictionary<string, LeaseListItem> View { get; } = new Dictionary<string, LeaseListItem>
        {
            [options.MembershipSelector[..^1] + options.WorkerId] =
                new(options.MembershipSelector[..^1] + options.WorkerId, "owner", 1, DateTimeOffset.UnixEpoch,
                    TimeSpan.FromSeconds(30), 0)
        };

        public IAsyncEnumerable<LeaseInventoryUpdate> Updates => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
