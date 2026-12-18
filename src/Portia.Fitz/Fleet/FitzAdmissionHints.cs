using System.Text;
using System.Text.Json;

namespace Cntryl.Portia;

sealed record AdmissionHint(
    int Version, string Selector, string Member, ulong Incarnation, DateTimeOffset Acquired,
    DateTimeOffset Observed, Dictionary<string, int> Targets);

// Membership alone determines who can contribute. This resource never participates in ownership.
sealed class FitzAdmissionHints(
    IKvClient client,
    WorkerAdmission admission,
    TimeProvider clock,
    int frameSize = FitzLimits.MaxFrameSize)
{
    const int MaximumPeerReadBatchSize = 128;

    readonly FitzOperationalFrames _frames = new(frameSize);
    ReadOnlyMemory<byte>? _cursor;
    Task _pending = Task.CompletedTask;

    internal async Task RunAsync(
        FleetRunOptions options,
        ILeaseInventoryObserver observer,
        Func<ILeaseInventoryObserver, CancellationToken, Task> callback,
        CancellationToken ct
    )
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await ExchangeAsync(options, observer, true, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var refresh = RefreshAsync();

        try
        {
            await callback(observer, ct).ConfigureAwait(false);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await refresh.ConfigureAwait(false);
        }

        async Task RefreshAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(options.ReconciliationInterval, clock, lifetime.Token).ConfigureAwait(false);
                    await ExchangeAsync(options, observer, false, lifetime.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }
    }

    async Task ExchangeAsync(FleetRunOptions options, ILeaseInventoryObserver observer, bool joining, CancellationToken ct)
    {
        // Bound the wait independently of transport cancellation. Only one exchange may be
        // outstanding, even if an unresponsive client outlives the membership callback.
        if (!_pending.IsCompleted)
        {
            admission.Align([], joining);
            return;
        }

        var duration = TimeSpan.FromMilliseconds(Math.Min(1000, options.ReconciliationInterval.TotalMilliseconds));
        using var deadline = new CancellationTokenSource(duration, clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = lifetime.Token;
        var aligned = false;
        var frameLimit = _frames.Size;
        // The reply contains stored values, whose sizes are unknown when packing lookup keys.
        var batchLimit = _frames.CanBatchResponses ? MaximumPeerReadBatchSize : 1;

        try
        {
            var selector = options.MembershipSelector;
            var route = "kv://" + selector[8..^1] + "portia-admission";
            var self = selector[..^1] + options.WorkerId;
            var members = observer.View;

            if (!observer.IsReady || !members.TryGetValue(self, out var local))
                return;

            var now = clock.GetUtcNow();
            var peers = new Dictionary<string, PeerTarget>(StringComparer.Ordinal);
            var others = SelectPeerSample(members, self);

            for (var offset = 0; offset < others.Length;)
            {
                var selected = new List<LeaseListItem>(batchLimit);
                var requests = new List<KvGetBatchRequest>(batchLimit);
                var remaining = frameLimit - FitzOperationalFrames.BatchHeaderBytes;

                while (offset < others.Length && requests.Count < batchLimit)
                {
                    var member = others[offset];
                    var request = new KvGetBatchRequest(route, Encoding.UTF8.GetBytes(member.Route));
                    var itemBytes = FitzOperationalFrames.BatchItemBytes(request);

                    if (itemBytes > remaining)
                    {
                        if (requests.Count == 0)
                            throw new InvalidOperationException("A Fitz admission peer key exceeds the configured frame limit.");

                        break;
                    }

                    selected.Add(member);
                    requests.Add(request);
                    remaining -= itemBytes;
                    offset++;
                }

                var read = client.GetBatchAsync(requests, token);
                _pending = read;
                var results = await read.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (results.Count != selected.Count)
                    throw new InvalidDataException("Fitz returned an invalid number of admission hint results.");

                // The inventory can change during each bounded read. Match responses against the
                // current holder, including a peer that rejoined on the same route.
                members = observer.View;

                if (!observer.IsReady || !members.TryGetValue(self, out var current) ||
                    current.HolderIncarnation != local.HolderIncarnation || current.AcquiredAt != local.AcquiredAt)
                {
                    return;
                }

                for (var i = 0; i < selected.Count; i++)
                {
                    var observed = selected[i];

                    if (results[i] is KvFound found && members.TryGetValue(observed.Route, out var peer) &&
                        peer.HolderIncarnation == observed.HolderIncarnation && peer.AcquiredAt == observed.AcquiredAt)
                    {
                        Merge(peers, found.Value.Span, peer, options, now);
                    }
                }
            }

            members = observer.View;

            if (!observer.IsReady || !members.TryGetValue(self, out var final) ||
                final.HolderIncarnation != local.HolderIncarnation || final.AcquiredAt != local.AcquiredAt)
            {
                return;
            }

            if (others.Any(observed => !members.TryGetValue(observed.Route, out var current) ||
                                       current.HolderIncarnation != observed.HolderIncarnation ||
                                       current.AcquiredAt != observed.AcquiredAt))
            {
                peers.Clear();
            }

            admission.Align(peers, joining);
            aligned = true;
            var hint = new AdmissionHint(1, selector, self, local.HolderIncarnation, local.AcquiredAt, now,
                admission.Targets());
            _pending = PublishAsync(route, hint, members, token);
            await _pending.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _ = _frames.TryLower(failure, frameLimit, ct);

            if (!ct.IsCancellationRequested)
                AdmissionMetrics.Record("hint_failure");

            // Observe late errors without allowing a stalled call to block this lease or
            // starting another exchange until the previous call has actually ended.
            _pending = ObserveAsync(_pending);
        }
        finally
        {
            if (!aligned)
                admission.Align([], joining);
        }

        static async Task ObserveAsync(Task pending) =>
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    static LeaseListItem[] SelectPeerSample(
        IReadOnlyDictionary<string, LeaseListItem> members,
        string self
    )
    {
        var selected = new List<LeaseListItem>(MaximumPeerReadBatchSize);
        var random = StableHash(self);
        var seen = 0;

        if (random == 0)
            random = 0x9e3779b9u;

        foreach (var member in members.Values)
        {
            if (member.Route == self)
                continue;

            seen++;

            if (selected.Count < MaximumPeerReadBatchSize)
            {
                selected.Add(member);
                continue;
            }

            var index = NextRandom(ref random) % (uint)seen;

            if (index < MaximumPeerReadBatchSize)
                selected[(int)index] = member;
        }

        return [.. selected];
    }

    static uint StableHash(string value)
    {
        var hash = 2166136261u;

        foreach (var character in value)
            hash = unchecked((hash ^ character) * 16777619u);

        return hash;
    }

    static uint NextRandom(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    async Task PublishAsync(
        string route,
        AdmissionHint hint,
        IReadOnlyDictionary<string, LeaseListItem> members,
        CancellationToken token
    )
    {
        await using var tx = await client.BeginAsync(route, KvMode.ReadWrite, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var page = await tx.ScanAsync(new KvScanQuery(StartKey: _cursor,
            Limit: _frames.CanBatchResponses ? 16u : 1u), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        foreach (var pair in page.Pairs)
        {
            if (!members.ContainsKey(Encoding.UTF8.GetString(pair.Key.Span)))
                await tx.DeleteAsync(pair.Key, token).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        await tx.PutAsync(Encoding.UTF8.GetBytes(hint.Member),
            JsonSerializer.SerializeToUtf8Bytes(hint, FitzJsonContext.Default.AdmissionHint), token).ConfigureAwait(false);
        await tx.CommitAsync(KvDurability.Buffered, token).ConfigureAwait(false);
        _cursor = page.HasMore && page.Pairs.Count > 0 ? AppendZero(page.Pairs[^1].Key.Span) : null;
    }

    static byte[] AppendZero(ReadOnlySpan<byte> key) => [.. key, 0];

    internal static void Merge(
        Dictionary<string, PeerTarget> peers,
        ReadOnlySpan<byte> value,
        LeaseListItem member,
        FleetRunOptions options,
        DateTimeOffset now
    )
    {
        AdmissionHint? hint;

        try
        {
            hint = JsonSerializer.Deserialize(value, FitzJsonContext.Default.AdmissionHint);
        }
        catch (JsonException)
        {
            return;
        }

        if (hint is not { Version: 1, Targets: not null } || hint.Selector != options.MembershipSelector ||
            hint.Member != member.Route || hint.Incarnation != member.HolderIncarnation ||
            hint.Acquired != member.AcquiredAt || hint.Observed > now ||
            now - hint.Observed >= options.ReconciliationInterval * 3 || hint.Targets.Values.Any(n => n < 1))
        {
            return;
        }

        foreach (var (name, target) in hint.Targets)
        {
            if (!peers.TryGetValue(name, out var existing) || target < existing.Target)
                peers[name] = new PeerTarget(target, hint.Observed);
        }
    }
}
