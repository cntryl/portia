namespace Cntryl.Portia;

/// <summary>
///     Decides which workers placement counts. Each worker settles separately, so one that keeps
///     restarting never counts and cannot hold back the others. A departure is decided within one
///     takeover grace plus one settle period.
/// </summary>
/// <remarks>
///     Waits count snapshots rather than time. A worker whose reconciliation runs late has not watched
///     the fleet for that long, and must not conclude that it is alone.
/// </remarks>
sealed class SettledMembership(int settle, int grace)
{
    // The membership lease each visible worker holds, and the snapshot that first showed it. A worker
    // that restarts holds a new lease, which shows the restart even when no snapshot caught it missing.
    readonly Dictionary<string, (LeaseListItem Lease, long Since)> _arrived = [with(StringComparer.Ordinal)];

    // The snapshot that first missed each counted worker. A brief return does not clear this, or a
    // worker that restarts faster than the grace period would keep work it never has time to run.
    readonly Dictionary<string, long> _left = [with(StringComparer.Ordinal)];
    HashSet<string>? _settled;
    long _now;
    long? _started;

    /// <summary>Gets the workers placement counts, or null before the first placement.</summary>
    internal IReadOnlySet<string>? Workers => _settled;

    /// <summary>Gets whether a counted worker has left and not yet settled again.</summary>
    internal bool HasLeft(string worker) => _left.ContainsKey(worker);

    /// <summary>Restarts every wait. A snapshot nobody saw cannot count toward a stable change.</summary>
    internal void Interrupt()
    {
        _arrived.Clear();
        _left.Clear();
        _started = null;
    }

    internal void Observe(IReadOnlyDictionary<string, LeaseListItem> present)
    {
        var now = ++_now;

        foreach (var (worker, arrival) in _arrived.ToArray())
        {
            if (present.TryGetValue(worker, out var lease) && IsSame(lease, arrival.Lease))
                continue;

            _ = _arrived.Remove(worker);

            if (_settled?.Contains(worker) == true)
                _ = _left.TryAdd(worker, now);
        }

        foreach (var (worker, lease) in present)
            _ = _arrived.TryAdd(worker, (lease, now));

        if (_settled is null)
        {
            // The first placement waits for workers that appeared while this one was settling, so a
            // fleet that starts together is placed once.
            if (!AwaitsArrival(_started ??= now, settle))
                _settled = present.Keys.Where(IsSteady).ToHashSet(StringComparer.Ordinal);

            return;
        }

        // Also covers a worker that was already missing when an interrupted view came back.
        foreach (var worker in _settled.Where(worker => !present.ContainsKey(worker)))
            _ = _left.TryAdd(worker, now);

        foreach (var worker in present.Keys.Where(IsSteady))
        {
            _ = _settled.Add(worker);
            _ = _left.Remove(worker);
        }

        // A replacement that arrives within the grace period takes the work directly, in one move.
        foreach (var (worker, since) in _left.ToArray())
        {
            if (now - since >= grace && !AwaitsArrival(since, grace))
            {
                _ = _settled.Remove(worker);
                _ = _left.Remove(worker);
            }
        }

        bool IsSteady(string worker) => now - _arrived[worker].Since >= settle;

        bool AwaitsArrival(long since, int window) => present.Keys.Any(worker => !IsSteady(worker)
            && (_settled?.Contains(worker) != true || HasLeft(worker))
            && _arrived[worker].Since - since <= window);

        // Renewals change neither value. A new connection or a new grant changes at least one.
        static bool IsSame(LeaseListItem left, LeaseListItem right) =>
            left.HolderIncarnation == right.HolderIncarnation && left.AcquiredAt == right.AcquiredAt;
    }
}
