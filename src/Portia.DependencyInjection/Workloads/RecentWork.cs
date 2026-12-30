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
    const int MaximumHintsPerShard = 256;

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
            ReportFailure(exception);
        }
    }

    void ReportFailure(Exception exception)
    {
        try
        {
            PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Notification, exception, logger);
        }
        catch (Exception loggingFailure) when (!FatalFailure.Contains(loggingFailure))
        {
            // The optional look-ahead cannot stop the shard if its logging sink fails.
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
        readonly Dictionary<string, RealmWatch> _watches = [with(StringComparer.Ordinal)];
        readonly Dictionary<string, Task> _stopping = [with(StringComparer.Ordinal)];
        HashSet<string> _realms = [];
        WorkloadPartition? _membership;
        long _sequence;

        /// <summary>Reconciles watches against the shard's current realms.</summary>
        internal void Observe(WorkloadPartition membership)
        {
            var realms = membership.Keys.Select(owner._index.Realm).OfType<string>()
                .CountBy(static realm => realm, StringComparer.Ordinal)
                .Where(static realm => realm.Value >= MinimumProcessors)
                .Select(static realm => realm.Key).ToHashSet(StringComparer.Ordinal);

            foreach (var realm in _realms.Except(realms))
                StopWatch(realm);

            lock (_gate)
            {
                _membership = membership;

                foreach (var (identity, found) in _found)
                {
                    if (realms.Contains(found.Realm) && membership.Contains(identity))
                        continue;

                    _ = _order.Remove(found);
                    _ = _found.Remove(identity);
                }
            }

            foreach (var (realm, stopping) in _stopping)
            {
                if (stopping.IsCompletedSuccessfully)
                    _ = _stopping.Remove(realm);
            }

            foreach (var realm in realms.Except(_realms))
            {
                var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var predecessor = _stopping.GetValueOrDefault(realm, Task.CompletedTask);
                var watch = WatchAsync(realm, predecessor, lifetime.Token);
                _watches.Add(realm, new RealmWatch(lifetime, watch, predecessor));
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
        internal void Stop()
        {
            foreach (var realm in _watches.Keys)
                StopWatch(realm);

            lock (_gate)
            {
                _membership = null;
                _found.Clear();
                _order.Clear();
            }
        }

        public async ValueTask DisposeAsync()
        {
            Stop();
            await Task.WhenAll(_stopping.Values).ConfigureAwait(false);
        }

        async Task WatchAsync(string realm, Task predecessor, CancellationToken stop)
        {
            try
            {
                await predecessor.WaitAsync(stop).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                await owner.WatchAsync(realm, (identity, committedAt) => Add(realm, identity, committedAt, stop), stop)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        void StopWatch(string realm)
        {
            if (!_watches.Remove(realm, out var watch))
                return;

            var cancellation = watch.Lifetime.CancelAsync();
            var finishing = FinishAsync(watch, cancellation);

            // If this replacement never started, the earlier watch is still the only barrier.
            // Repeated membership changes must not grow a chain behind its pending disposal.
            if (watch.Predecessor.IsCompleted)
                _stopping[realm] = finishing;
        }

        async Task FinishAsync(RealmWatch watch, Task cancellation)
        {
            using var lifetime = watch.Lifetime;
            var joining = Task.WhenAll(cancellation, watch.Running);

            try
            {
                await joining.ConfigureAwait(false);
            }
            catch (Exception exception) when (!FatalFailure.Contains(joining.Exception ?? exception))
            {
                owner.ReportFailure(joining.Exception ?? exception);
            }
        }

        // Keep only recent hints for owned processors. The ordinary membership scan covers dropped hints.
        void Add(string realm, WorkloadIdentity identity, ulong committedAt, CancellationToken stop)
        {
            lock (_gate)
            {
                if (stop.IsCancellationRequested || _membership?.Contains(identity) != true)
                    return;

                if (_found.TryGetValue(identity, out var previous))
                {
                    if (previous.CommittedAt >= committedAt)
                        return;

                    _ = _order.Remove(previous);
                }
                else if (_found.Count == MaximumHintsPerShard && _order.Max is { } oldest)
                {
                    if (oldest.CommittedAt >= committedAt)
                        return;

                    _ = _order.Remove(oldest);
                    _ = _found.Remove(oldest.Identity);
                }

                _ = _order.Add(_found[identity] = new Found(identity, committedAt, ++_sequence, realm));
            }
        }

        sealed record RealmWatch(CancellationTokenSource Lifetime, Task Running, Task Predecessor);
        sealed record Found(WorkloadIdentity Identity, ulong CommittedAt, long Order, string Realm);
    }
}
