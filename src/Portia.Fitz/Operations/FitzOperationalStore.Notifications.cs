using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cntryl.Portia;

sealed record FitzBlockDelivery(
    OperationalBlockNotice Notice,
    OperationalBlockClearance? Clearance,
    DateTimeOffset EnqueuedAt,
    Guid Claim = default,
    int Failures = 0,
    DateTimeOffset? RetryAt = null);

sealed record FitzBlockClaim(ReadOnlyMemory<byte> Key, FitzBlockDelivery Delivery);

public sealed partial class FitzOperationalStore
{
    // The checkpoint key encodes pattern and generation. The state key adds exact scope.
    static string DeliveryTarget(OperationalTarget target) =>
        Convert.ToHexStringLower(SHA256.HashData(Key(target).Span));

    internal string DeliveryLease(OperationalTarget target)
    {
        var realm = _route[5..].Split('/')[0];
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_route + DeliveryTarget(target))));
        return $"lease://{realm}/portia-block-notifications/{hash}";
    }

    static string RowPrefix(OperationalTarget target) => $"operations-block-v1/{DeliveryTarget(target)}/";
    static byte[] MarkerKey(OperationalTarget target) =>
        Encoding.UTF8.GetBytes($"operations-block-marker-v1/{DeliveryTarget(target)}");

    static KvScanQuery Rows(OperationalTarget target, uint limit, ReadOnlyMemory<byte>? after = null)
    {
        var prefix = RowPrefix(target);
        // '0' immediately follows '/' in byte order, giving the prefix an exclusive upper bound.
        return new KvScanQuery(after ?? Encoding.UTF8.GetBytes(prefix), Encoding.UTF8.GetBytes(prefix[..^1] + "0"),
            limit, StartExclusive: after.HasValue);
    }

    static FitzBlockDelivery DecodeDelivery(ReadOnlyMemory<byte> value) =>
        JsonSerializer.Deserialize(value.Span, FitzJsonContext.Default.FitzBlockDelivery)
        ?? throw new InvalidDataException("Fitz returned an invalid operational block delivery.");

    static Task PutDeliveryAsync(
        IKvTransaction tx,
        ReadOnlyMemory<byte> key,
        FitzBlockDelivery delivery,
        CancellationToken ct
    ) =>
        tx.PutAsync(key, JsonSerializer.SerializeToUtf8Bytes(delivery, FitzJsonContext.Default.FitzBlockDelivery), ct);

    // Within a transition revision, the clearance (0) precedes the replacement record (1).
    static ReadOnlyMemory<byte> RowKey(OperationalTarget target, long revision, char order) =>
        Encoding.UTF8.GetBytes(RowPrefix(target) + revision.ToString("D19", CultureInfo.InvariantCulture) + order);

    static async ValueTask<(FitzBlockDelivery Delivery, bool Enqueued)> EnsureRecordedAsync(
        IKvTransaction tx,
        OperationalProcessorState state,
        OperationalBlock block,
        CancellationToken ct
    )
    {
        var markerKey = MarkerKey(state.Target);
        var marker = await tx.GetAsync(markerKey, ct).ConfigureAwait(false);

        if (marker is KvFound { Value: var bytes })
        {
            var recorded = DecodeDelivery(bytes);

            if (MatchesBlock(recorded.Notice, block))
                return (recorded, false);
        }

        var row = RecordDelivery(state, block);
        await PutDeliveryAsync(tx, RowKey(state.Target, block.FailureRevision, '1'), row, ct).ConfigureAwait(false);
        await PutDeliveryAsync(tx, markerKey, row, ct).ConfigureAwait(false);
        return (row, true);
    }

    static bool MatchesBlock(OperationalBlockNotice notice, OperationalBlock block) =>
        notice.AttemptId == block.AttemptId && notice.FailureRevision == block.FailureRevision;

    static FitzBlockDelivery RecordDelivery(OperationalProcessorState state, OperationalBlock block)
    {
        var attempt = state.Attempts.SingleOrDefault(a => a.Id == block.AttemptId);
        var at = attempt?.CompletedAt ?? state.RetainedSince;
        return new FitzBlockDelivery(new OperationalBlockNotice(state.Target, state.Kind, block.AttemptId,
            block.FailureRevision, at, attempt?.FailureStage, attempt?.FailureKind, attempt?.FailureDetail),
            null, at);
    }

    async ValueTask PutBlockTransitionAsync(
        IKvTransaction tx,
        OperationalProcessorState? before,
        OperationalProcessorState after,
        CancellationToken ct
    )
    {
        if (!_notificationScopes.Contains(after.Target.Scope) || before?.Block == after.Block)
            return;

        if (before?.Block is { } oldBlock)
        {
            // A writer may clear a pre-upgrade block before the dispatcher sees it.
            var (recorded, _) = await EnsureRecordedAsync(tx, before, oldBlock, ct).ConfigureAwait(false);
            var clearance = after.Block is null ? after.BlockClearance : null;
            var row = recorded with
            {
                Clearance = clearance ?? new OperationalBlockClearance(OperationalBlockClearanceReason.Superseded,
                    after.BlockClearance?.RepairPlanId),
                EnqueuedAt = _clock.GetUtcNow()
            };
            await PutDeliveryAsync(tx, RowKey(after.Target, after.Revision, '0'), row, ct).ConfigureAwait(false);
            await tx.DeleteAsync(MarkerKey(after.Target), ct).ConfigureAwait(false);
        }

        if (after.Block is { } newBlock)
            _ = await EnsureRecordedAsync(tx, after, newBlock, ct).ConfigureAwait(false);
    }

    internal async ValueTask<bool> HasDispatchWorkAsync(
        OperationalTarget target,
        DateTimeOffset now,
        CancellationToken ct
    )
    {
        if (!_notificationScopes.Contains(target.Scope))
            return false;

        await using var tx = await _client.BeginAsync(FitzKvCheckpoints.WorkloadRoute(_route, target.Identity),
            KvMode.ReadOnly, ct).ConfigureAwait(false);
        var head = await tx.ScanAsync(Rows(target, 1), ct).ConfigureAwait(false);

        if (head.Pairs.Count != 0)
            return DecodeDelivery(head.Pairs[0].Value).RetryAt is not { } retryAt || retryAt <= now;

        var stored = await tx.GetAsync(Key(target), ct).ConfigureAwait(false);

        if (stored is not KvFound foundState)
            return false;

        var journal = DecodeState(FitzOperationalFacts.ReadHead(foundState.Value), target);

        if (journal.Block is not { } block)
            return false;

        var marker = await tx.GetAsync(MarkerKey(target), ct).ConfigureAwait(false);

        if (marker is not KvFound found)
            return true;

        return !MatchesBlock(DecodeDelivery(found.Value).Notice, block);
    }

    internal async ValueTask<FitzBlockClaim?> ClaimAsync(
        OperationalTarget target,
        DateTimeOffset now,
        CancellationToken ct
    )
    {
        if (!_notificationScopes.Contains(target.Scope))
            return null;

        FitzBlockClaim? claim = null;
        _ = await WriteAsync(target.Identity, async tx =>
        {
            claim = null;
            ct.ThrowIfCancellationRequested();
            var head = await tx.ScanAsync(Rows(target, 1), ct).ConfigureAwait(false);
            FitzBlockDelivery delivery;
            ReadOnlyMemory<byte> key;

            if (head.Pairs.Count == 0)
            {
                var state = await ReadStateAsync(tx, target, ct).ConfigureAwait(false);

                if (state?.Block is not { } block)
                    return false;

                var (recorded, enqueued) = await EnsureRecordedAsync(tx, state, block, ct).ConfigureAwait(false);

                if (!enqueued)
                    return false;

                key = RowKey(target, block.FailureRevision, '1');
                delivery = recorded;
            }
            else
            {
                var pair = head.Pairs[0];
                key = pair.Key;
                delivery = DecodeDelivery(pair.Value);

                if (delivery.RetryAt > now)
                    return false;
            }

            // Broker leases are process-local. A durable random claim remains comparable
            // across broker restart and is replaced only when a lease admits another delivery.
            delivery = delivery with { Claim = Guid.NewGuid() };
            await PutDeliveryAsync(tx, key, delivery, ct).ConfigureAwait(false);
            claim = new FitzBlockClaim(key, delivery);
            ct.ThrowIfCancellationRequested();
            return true;
        }, ct).ConfigureAwait(false);
        return claim;
    }

    internal ValueTask<bool> SettleAsync(
        OperationalTarget target,
        FitzBlockClaim claim,
        DateTimeOffset? failedAt,
        CancellationToken ct
    )
        => WriteAsync(target.Identity, async tx =>
        {
            ct.ThrowIfCancellationRequested();
            var existing = await tx.GetAsync(claim.Key, ct).ConfigureAwait(false);

            if (existing is not KvFound found || DecodeDelivery(found.Value).Claim != claim.Delivery.Claim)
                return false;

            if (failedAt is { } at)
            {
                var failures = Math.Min(claim.Delivery.Failures + 1, 10);
                var retryAt = at + TimeSpan.FromSeconds(Math.Min(1 << (failures - 1), 60));
                await PutDeliveryAsync(tx, claim.Key,
                    claim.Delivery with { Claim = Guid.Empty, Failures = failures, RetryAt = retryAt }, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await tx.DeleteAsync(claim.Key, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            return true;
        }, ct);

    async ValueTask<OperationalNotificationHealth?> IOperationalNotificationHealthStore.ReadNotificationHealthAsync(
        OperationalScope scope,
        CancellationToken ct
    )
    {
        if (!_notificationScopes.Contains(scope))
            return null;

        var pending = 0;
        var retrying = 0;
        DateTimeOffset? oldest = null;

        foreach (var target in await ListTargetsAsync(scope, ct).ConfigureAwait(false))
        {
            await using var tx = await _client.BeginAsync(FitzKvCheckpoints.WorkloadRoute(_route, target.Identity),
                KvMode.ReadOnly, ct).ConfigureAwait(false);
            ReadOnlyMemory<byte>? after = null;

            while (true)
            {
                var page = await tx.ScanAsync(Rows(target, 64, after), ct).ConfigureAwait(false);

                foreach (var pair in page.Pairs)
                {
                    var row = DecodeDelivery(pair.Value);
                    pending++;

                    if (row.Failures > 0)
                        retrying++;

                    if (oldest is null || row.EnqueuedAt < oldest)
                        oldest = row.EnqueuedAt;
                }

                if (!page.HasMore || page.Pairs.Count == 0)
                    break;

                after = page.Pairs[^1].Key;
            }
        }

        return new OperationalNotificationHealth(pending, retrying, oldest);
    }
}
