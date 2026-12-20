namespace Cntryl.Portia;

/// <summary>Holds a renewable worker lease and owns its fleet inventory observer for that lease's lifetime.</summary>
/// <param name="client">The concrete application's Fitz lease client.</param>
public sealed class FitzFleetMembership(ILeaseClient client) : IFleetMembership
{
    readonly ILeaseClient _client = client ?? throw new ArgumentNullException(nameof(client));

    internal FitzAdmissionHints? Hints { get; init; }

    /// <inheritdoc />
    public Task RunAsync(
        FleetRunOptions options,
        Func<ILeaseInventoryObserver, CancellationToken, Task> callback,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(callback);
        options.Validate([]);
        // The callback finds itself in the inventory by this ID, so one generated here would be unknowable.
        var workerId = options.WorkerId ?? throw new ArgumentException(
            $"Fleet membership requires {nameof(FleetRunOptions)}.{nameof(FleetRunOptions.WorkerId)}; "
            + $"{nameof(FleetPartitionRunner)} supplies one when it is not configured.", nameof(options));
        return RunLeaseAsync(options, workerId, callback, ct);
    }

    async Task RunLeaseAsync(
        FleetRunOptions options,
        string workerId,
        Func<ILeaseInventoryObserver, CancellationToken, Task> callback,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        using var leaseDeadline = new CancellationTokenSource();
        using var worker = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Start the bound before signaling work cancellation. The lease can renew while
        // the worker drains its partitions and closes the observer.
        await using var stop = ct.Register(() => leaseDeadline.CancelAfter(options.PartitionStopTimeout));
        await _client.WithLeaseAsync(options.MembershipSelector[..^1] + workerId,
            TimeSpan.FromSeconds(options.TtlSeconds),
            async (_, leaseCt) =>
            {
                using var work = CancellationTokenSource.CreateLinkedTokenSource(leaseCt, worker.Token);
                work.Token.ThrowIfCancellationRequested();
                await using var observer = await _client.ObserveAsync(options.MembershipSelector,
                        new LeaseObserveOptions { ReconciliationInterval = options.ReconciliationInterval },
                        work.Token)
                    .ConfigureAwait(false);
                work.Token.ThrowIfCancellationRequested();

                if (Hints is null)
                {
                    await callback(observer, work.Token).ConfigureAwait(false);
                    return;
                }

                await Hints.RunAsync(options, observer, callback, work.Token).ConfigureAwait(false);
            }, new LeaseExecutionOptions(), leaseDeadline.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }
}
