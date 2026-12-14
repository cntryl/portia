using System.Text;
using System.Text.Json;

namespace Cntryl.Portia;

sealed record AdmissionHint(
    int Version, string Selector, string Member, ulong Incarnation, DateTimeOffset Acquired,
    DateTimeOffset Observed, Dictionary<string, int> Targets);

// Membership alone determines who can contribute. This resource never participates in ownership.
sealed class FitzAdmissionHints(IKvClient client, WorkerAdmission admission, TimeProvider clock)
{
    ReadOnlyMemory<byte>? _cursor;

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
        var selector = options.MembershipSelector;
        var route = "kv://" + selector[8..^1] + "portia-admission";
        var self = selector[..^1] + options.WorkerId;
        var peers = new Dictionary<string, PeerTarget>(StringComparer.Ordinal);
        var aligned = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(1000, options.ReconciliationInterval.TotalMilliseconds)));
        var token = timeout.Token;

        try
        {
            var members = observer.View;

            if (!observer.IsReady || !members.TryGetValue(self, out var local))
                return;

            var others = members.Values.Where(item => item.Route != self).ToArray();
            var results = await client.GetBatchAsync(others.Select(item =>
                new KvGetBatchRequest(route, Encoding.UTF8.GetBytes(item.Route))).ToArray(), token).ConfigureAwait(false);
            var now = clock.GetUtcNow();

            for (var i = 0; i < others.Length; i++)
            {
                if (results[i] is KvFound found)
                    Merge(peers, found.Value.Span, others[i], options, now);
            }

            admission.Align(peers, joining);
            aligned = true;
            var hint = new AdmissionHint(1, selector, self, local.HolderIncarnation, local.AcquiredAt, now,
                admission.Targets());
            await using var tx = await client.BeginAsync(route, KvMode.ReadWrite, token).ConfigureAwait(false);
            var page = await tx.ScanAsync(new KvScanQuery(StartKey: _cursor, Limit: 16), token).ConfigureAwait(false);

            foreach (var pair in page.Pairs)
            {
                if (!members.ContainsKey(Encoding.UTF8.GetString(pair.Key.Span)))
                    await tx.DeleteAsync(pair.Key, token).ConfigureAwait(false);
            }

            await tx.PutAsync(Encoding.UTF8.GetBytes(self),
                JsonSerializer.SerializeToUtf8Bytes(hint, FitzJsonContext.Default.AdmissionHint), token).ConfigureAwait(false);
            await tx.CommitAsync(KvDurability.Buffered, token).ConfigureAwait(false);
            _cursor = page.HasMore && page.Pairs.Count > 0 ? AppendZero(page.Pairs[^1].Key.Span) : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            AdmissionMetrics.Record("hint_failure");
            // KV is optional. A lost publication expires without affecting the membership lease.
        }
        finally
        {
            if (!aligned)
                admission.Align([], joining);
        }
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
