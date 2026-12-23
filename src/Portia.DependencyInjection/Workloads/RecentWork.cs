using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Tells a starting shard which of its processors have the newest events, so they run before idle ones.
/// </summary>
/// <remarks>
///     This only orders first passes. Each processor still loads its own checkpoint and reads its own source,
///     and the shard's scan still starts every processor that is not named here.
/// </remarks>
sealed class RecentWork(IDomainEventNotifier notifier, IRecentStreamSource source, WorkloadStreamIndex index, ILogger? logger)
{
    const int EventsPerRealm = 64;

    // Looking up a realm costs about as much as one pass, so it only pays when it can reorder several.
    internal const int MinimumProcessors = 8;

    // Shared by every shard on the worker, so a reload leaves the connection free for leases and passes.
    readonly PassGate _requests = new(8);
    readonly WorkloadStreamIndex _index = index;

    internal static RecentWork? Create(IDomainEventNotifier? notifier, IEnumerable<CoordinatedWorkload> workloads, ILogger? logger) =>
        notifier is IRecentStreamSource source ? new RecentWork(notifier, source, new WorkloadStreamIndex(workloads), logger) : null;

    internal Shard Open(CancellationToken ct) => new(this, ct);

    // The subscription comes first, so an event committed after the read causes another one.
    async Task WatchAsync(string realm, Action<WorkloadIdentity, ulong> found, CancellationToken ct)
    {
        try
        {
            var commits = await LimitAsync(() => notifier.SubscribeAsync(EventStreamPattern.ForPattern(realm), ct), ct)
                .ConfigureAwait(false);
            await using var subscription = commits.ConfigureAwait(false);
            var position = 0UL;

            while (true)
            {
                var from = position;
                var recent = await LimitAsync(() => source.ReadRecentStreamsAsync(realm, from, EventsPerRealm, ct), ct)
                    .ConfigureAwait(false);
                position = recent.Position;

                foreach (var (stream, committedAt) in recent.Items.DistinctBy(static item => item.Stream))
                {
                    foreach (var identity in _index.Match(stream))
                        found(identity, committedAt);
                }

                await commits.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // The scan reaches these processors in its own order.
            PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Notification, exception, logger);
        }
    }

    async ValueTask<T> LimitAsync<T>(Func<ValueTask<T>> request, CancellationToken ct)
    {
        await _requests.EnterAsync(false, ct).ConfigureAwait(false);

        try
        {
            return await request().ConfigureAwait(false);
        }
        finally
        {
            _requests.Exit();
        }
    }

    /// <summary>The processors one shard should start first. Only the shard's driver calls its methods.</summary>
    internal sealed class Shard(RecentWork owner, CancellationToken ct) : IAsyncDisposable
    {
        readonly Lock _gate = new();
        readonly Dictionary<WorkloadIdentity, Found> _found = [];
        readonly SortedSet<Found> _order = [with(Comparer<Found>.Create(static (left, right) =>
        {
            var newest = right.CommittedAt.CompareTo(left.CommittedAt);
            return newest == 0 ? left.Order.CompareTo(right.Order) : newest;
        }))];
        readonly List<Task> _watches = [];
        HashSet<string> _realms = [];
        CancellationTokenSource? _lifetime;
        long _sequence;

        /// <summary>Watches the realms that were not in the shard's previous membership.</summary>
        internal void Observe(WorkloadPartition membership)
        {
            var realms = membership.Keys.Select(owner._index.Realm).OfType<string>()
                .CountBy(static realm => realm, StringComparer.Ordinal)
                .Where(static realm => realm.Value >= MinimumProcessors)
                .Select(static realm => realm.Key).ToHashSet(StringComparer.Ordinal);
            _ = _watches.RemoveAll(static watch => watch.IsCompleted);

            foreach (var realm in realms.Except(_realms))
            {
                _lifetime ??= CancellationTokenSource.CreateLinkedTokenSource(ct);
                _watches.Add(owner.WatchAsync(realm, Add, _lifetime.Token));
            }

            _realms = realms;
        }

        /// <summary>Takes the processor whose source has the newest event.</summary>
        internal bool TryTake([NotNullWhen(true)] out WorkloadIdentity? identity)
        {
            lock (_gate)
            {
                identity = _order.Min?.Identity;

                if (identity is null)
                    return false;

                _ = _order.Remove(_found[identity]);
                return _found.Remove(identity);
            }
        }

        /// <summary>Ends the watches once every processor has started and has its own subscription.</summary>
        internal async ValueTask StopAsync()
        {
            if (_lifetime is not { } lifetime)
                return;

            _lifetime = null;

            using (lifetime)
                await lifetime.CancelAsync().ConfigureAwait(false);

            lock (_gate)
            {
                _found.Clear();
                _order.Clear();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
            await Task.WhenAll(_watches).ConfigureAwait(false);
        }

        // One place per processor, moved forward by a newer event, so this never outgrows the shard.
        void Add(WorkloadIdentity identity, ulong committedAt)
        {
            lock (_gate)
            {
                if (_found.TryGetValue(identity, out var previous))
                {
                    if (previous.CommittedAt >= committedAt)
                        return;

                    _ = _order.Remove(previous);
                }

                _ = _order.Add(_found[identity] = new Found(identity, committedAt, ++_sequence));
            }
        }

        sealed record Found(WorkloadIdentity Identity, ulong CommittedAt, long Order);
    }
}
