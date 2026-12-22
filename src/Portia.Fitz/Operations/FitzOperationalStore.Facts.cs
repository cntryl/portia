using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia;

public sealed partial class FitzOperationalStore
{
    internal const int MaxTargetPageSize = 128;
    internal readonly record struct OperationalTargetEntry(OperationalTarget Target, string Cursor);
    internal readonly record struct OperationalTargetPage(
        OperationalTargetEntry[] Targets,
        int IndexCount,
        bool HasMore);

    sealed record Journal(
        OperationalProcessorState? State,
        IReadOnlyList<FactReference> Facts);

    readonly record struct FactReference(string Name, ReadOnlyMemory<byte> Digest);

    // Bytes counts only the facts and head this write stored, not the facts it kept.
    readonly record struct JournalWrite(IReadOnlyList<FactReference> References, long Bytes);

    static int BatchCount(ReadOnlySpan<KvGetBatchRequest> requests, int frameSize)
    {
        var remaining = frameSize - FitzOperationalFrames.BatchHeaderBytes;
        var count = 0;

        foreach (var request in requests)
        {
            var size = FitzOperationalFrames.BatchItemBytes(request);

            if (size > remaining || count == 1024)
                break;

            remaining -= size;
            count++;
        }

        return count > 0 ? count : throw OperationalJournalSizeException.Refused();
    }

    async Task<IReadOnlyList<KvGetResult>> ReadBatchAsync(
        ReadOnlyMemory<KvGetBatchRequest> requests,
        CancellationToken ct
    )
    {
        IReadOnlyList<KvGetResult> results;

        try
        {
            results = await _client.GetBatchAsync(requests.ToArray(), ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (FitzOperationalTransientFailures.IsRecognized(exception))
        {
            throw FitzOperationalTransientFailures.Translate(exception);
        }

        if (results.Count != requests.Length)
            throw new InvalidDataException("Fitz returned an invalid number of results for the operational batch.");

        return results;
    }

    async ValueTask<KvGetResult> ReadRootAsync(KvGetBatchRequest request, CancellationToken ct)
    {
        var frameSize = _frames.Size;

        try
        {
            try
            {
                return await GetAsync(frameSize).ConfigureAwait(false);
            }
            catch (Exception exception) when (_frames.TryLower(exception, frameSize, ct))
            {
                return await GetAsync(_frames.Size).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (FitzOperationalFrames.IsSizeRefusal(exception))
        {
            throw OperationalJournalSizeException.Refused(exception);
        }

        async Task<KvGetResult> GetAsync(int limit)
        {
            if (FitzOperationalFrames.BatchHeaderBytes + FitzOperationalFrames.BatchItemBytes(request) > limit)
                throw OperationalJournalSizeException.Refused();

            return (await ReadBatchAsync(new[] { request }, ct).ConfigureAwait(false))[0];
        }
    }

    async ValueTask<OperationalProcessorState?> ReadListedStateAsync(
        KvGetResult result,
        OperationalTarget target,
        KvGetBatchRequest request,
        CancellationToken ct,
        bool remember = false
    )
    {
        if (result is not KvFound found)
            return null;

        var header = FitzOperationalFacts.ReadHead(found.Value);

        if (header.FactCount == 0)
            return DecodeState(header, target);

        // The batch identified a fact-backed document. Read the head again inside the
        // snapshot, since a writer may have replaced it between the two calls.
        try
        {
            await using var tx = await _client.BeginAsync(request.Route, KvMode.ReadOnly, ct).ConfigureAwait(false);
            var journal = await ReadJournalAsync(tx, new FitzOperationalFacts(tx, request.Key, _frames.Size),
                request.Key, target, ct).ConfigureAwait(false);

            if (remember && journal.State is { } state)
                _references.TryAdd(state, journal.Facts);

            return journal.State;
        }
        catch (Exception exception) when (FitzOperationalFrames.IsSizeRefusal(exception))
        {
            throw OperationalJournalSizeException.Refused(exception);
        }
        catch (Exception exception) when (FitzOperationalTransientFailures.IsRecognized(exception))
        {
            throw FitzOperationalTransientFailures.Translate(exception);
        }
    }

    async ValueTask<OperationalProcessorState?> ReadStateAsync(
        IKvTransaction tx,
        OperationalTarget target,
        CancellationToken ct
    )
    {
        var key = Key(target);
        return (await ReadJournalAsync(tx, new FitzOperationalFacts(tx, key, _frames.Size), key, target, ct)
            .ConfigureAwait(false)).State;
    }

    async ValueTask<Journal> ReadJournalAsync(
        IKvTransaction tx,
        FitzOperationalFacts document,
        ReadOnlyMemory<byte> key,
        OperationalTarget target,
        CancellationToken ct,
        OperationalProcessorState? known = null
    )
    {
        if (await tx.GetAsync(key, ct).ConfigureAwait(false) is not KvFound found)
            return new Journal(null, []);

        var header = FitzOperationalFacts.ReadHead(found.Value);
        var head = DecodeState(header, target);

        if (TryReuseJournal(head, header.FactCount, known) is { } factsFromKnown)
            return new Journal(known, factsFromKnown);

        if (header.FactCount == 0)
            return new Journal(head, []);

        var attempts = new List<OperationalAttempt>();
        var plans = new List<RepairPlan>();
        var approvals = new List<RepairApproval>();
        var repairs = new List<OperationalRepair>();
        var facts = new List<FactReference>();

        await foreach (var fact in document.ReadAsync(ct).ConfigureAwait(false))
        {
            if (fact.Name.Length != 51 || fact.Name[1] != '/' || fact.Name[31] != '/')
                throw new InvalidDataException("A Fitz operational fact has an invalid key.");

            var body = fact.Bytes.Span;
            var json = FitzJsonContext.Default;

            switch (fact.Name[0])
            {
                case 'a':
                    attempts.Add(Decode(body, json.OperationalAttempt));
                    break;
                case 'p':
                    plans.Add(Decode(body, json.RepairPlan));
                    break;
                case 's':
                    approvals.Add(Decode(body, json.RepairApproval));
                    break;
                case 'r':
                    repairs.Add(Decode(body, json.OperationalRepair));
                    break;
                default:
                    throw new InvalidDataException("A Fitz operational fact code is unsupported.");
            }

            facts.Add(new FactReference(fact.Name, fact.Digest));
        }

        header.RequireFactCount(facts.Count);
        return new Journal(head with { Attempts = attempts, Plans = plans, Approvals = approvals, Repairs = repairs },
            facts);
    }

    IReadOnlyList<FactReference>? TryReuseJournal(
        OperationalProcessorState head,
        int factCount,
        OperationalProcessorState? known
    )
    {
        if (known is null || known.Target != head.Target || known.Revision != head.Revision ||
            known.OwnerSession != head.OwnerSession || !_references.TryGetValue(known, out var references))
        {
            return null;
        }

        if (references.Count != factCount)
            throw new InvalidDataException("The Fitz operational head changed its fact count without advancing revision.");

        return references;
    }

    static T Decode<T>(ReadOnlySpan<byte> bytes, JsonTypeInfo<T> type)
    {
        try
        {
            return JsonSerializer.Deserialize(bytes, type)
                ?? throw new InvalidDataException("The Fitz operational document is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The Fitz operational document is invalid.", exception);
        }
    }

    static OperationalProcessorState DecodeState(FitzOperationalFacts.Head head, OperationalTarget target)
    {
        var state = Decode(head.Body.Span, FitzJsonContext.Default.OperationalProcessorState);

        if (state.Target != target)
            throw new InvalidDataException("The operational document does not match the requested target.");

        if (state is not { Attempts.Count: 0, Plans.Count: 0, Approvals.Count: 0, Repairs.Count: 0 })
            throw new InvalidDataException("A Fitz operational head contains invalid inline facts.");

        return state;
    }

    static async ValueTask<JournalWrite> WriteJournalAsync(
        FitzOperationalFacts document,
        Journal prior,
        OperationalProcessorState state,
        CancellationToken ct
    )
    {
        var json = FitzJsonContext.Default;
        var count = checked(state.Attempts.Count + state.Plans.Count + state.Approvals.Count + state.Repairs.Count);
        var written = new List<FactReference>(count);
        var stored = 0L;
        await WriteFactsAsync('a', prior.State?.Attempts, state.Attempts, a => a.Id, json.OperationalAttempt)
            .ConfigureAwait(false);
        await WriteFactsAsync('p', prior.State?.Plans, state.Plans, p => p.Id, json.RepairPlan).ConfigureAwait(false);
        await WriteFactsAsync('s', prior.State?.Approvals, state.Approvals, a => a.PlanId, json.RepairApproval)
            .ConfigureAwait(false);
        await WriteFactsAsync('r', prior.State?.Repairs, state.Repairs, r => r.Id, json.OperationalRepair)
            .ConfigureAwait(false);
        var head = state with { Attempts = [], Plans = [], Approvals = [], Repairs = [] };
        var headBytes = JsonSerializer.SerializeToUtf8Bytes(head, json.OperationalProcessorState);
        await document.WriteHeadAsync(headBytes, count, ct).ConfigureAwait(false);
        return new JournalWrite(written, stored + headBytes.Length);

        async ValueTask WriteFactsAsync<T>(
            char kind,
            IReadOnlyList<T>? before,
            IReadOnlyList<T> after,
            Func<T, Guid> identity,
            JsonTypeInfo<T> type
        )
        {
            var old = prior.Facts.Where(fact => fact.Name[0] == kind).ToArray();
            var byId = new Dictionary<Guid, (FactReference Reference, T Value)>(old.Length);

            for (var index = 0; index < old.Length; index++)
                byId.Add(identity(before![index]), (old[index], before[index]));

            var reused = new HashSet<string>(StringComparer.Ordinal);
            string? last = null;

            for (var index = 0; index < after.Count; index++)
            {
                var item = after[index];
                var ordered = byId.TryGetValue(identity(item), out var previous) &&
                              StringComparer.Ordinal.Compare(previous.Reference.Name, last) > 0;

                if (ordered && ReferenceEquals(previous.Value, item))
                {
                    Reuse(previous.Reference);
                    continue;
                }

                var bytes = JsonSerializer.SerializeToUtf8Bytes(item, type);
                var digest = SHA256.HashData(bytes);
                var name = FitzOperationalFacts.OrderedName(kind, state.Revision, index, state.Revision);

                if (ordered)
                {
                    if (digest.AsSpan().SequenceEqual(previous.Reference.Digest.Span))
                    {
                        Reuse(previous.Reference);
                        continue;
                    }

                    // An updated fact keeps its sort position and gets a new immutable value.
                    name = previous.Reference.Name[..32] + name[32..];
                }

                await document.InsertAsync(name, bytes, ct).ConfigureAwait(false);
                stored += bytes.Length;
                written.Add(new FactReference(name, digest));
                last = name;
            }

            foreach (var fact in old)
            {
                if (!reused.Contains(fact.Name))
                    await document.DeleteAsync(fact.Name, ct).ConfigureAwait(false);
            }

            void Reuse(FactReference previous)
            {
                _ = reused.Add(previous.Name);
                written.Add(previous);
                last = previous.Name;
            }
        }
    }

    string IndexRoute(OperationalScope scope) => FitzKvCheckpoints.WorkloadRoute(_route,
        "portia-operations-index", ScopeName(scope));

    static string ScopeName(OperationalScope scope) => scope.Tenant is null ? "global" : "tenant:" + scope.Tenant;

    static ReadOnlyMemory<byte> IndexKey(OperationalScope scope) =>
        Encoding.UTF8.GetBytes("operations-index-v1\0" + ScopeName(scope));

    static string IndexFact(OperationalTarget target) => Convert.ToHexStringLower(SHA256.HashData(Key(target).Span));

    internal async ValueTask<OperationalTarget[]> ListTargetsAsync(OperationalScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        var key = IndexKey(scope);

        try
        {
            await using var tx = await _client.BeginAsync(IndexRoute(scope), KvMode.ReadOnly, ct).ConfigureAwait(false);

            if (await tx.GetAsync(key, ct).ConfigureAwait(false) is not KvFound found)
                return [];

            var header = ReadIndexHead(found);
            var targets = new List<OperationalTarget>();
            var facts = new FitzOperationalFacts(tx, key, _frames.Size);
            var count = 0;

            await foreach (var fact in facts.ReadAsync(ct).ConfigureAwait(false))
            {
                count++;
                var target = Decode(fact.Bytes.Span, FitzJsonContext.Default.OperationalTarget);

                if (fact.Name != IndexFact(target))
                    throw new InvalidDataException("A Fitz operational index key does not match its target.");

                if (target.Scope == scope)
                    targets.Add(target);
            }

            header.RequireFactCount(count);
            return targets.ToArray();
        }
        catch (Exception exception) when (FitzOperationalFrames.IsSizeRefusal(exception))
        {
            throw OperationalJournalSizeException.Refused(exception);
        }
    }

    internal async ValueTask<OperationalTargetPage> ListTargetPageAsync(
        OperationalScope scope,
        string? after,
        int pageSize,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, MaxTargetPageSize);
        var key = IndexKey(scope);

        try
        {
            await using var tx = await _client.BeginAsync(IndexRoute(scope), KvMode.ReadOnly, ct).ConfigureAwait(false);

            if (await tx.GetAsync(key, ct).ConfigureAwait(false) is not KvFound found)
                return new OperationalTargetPage([], 0, false);

            var header = ReadIndexHead(found);
            var facts = new FitzOperationalFacts(tx, key, _frames.Size);
            var targets = new List<OperationalTargetEntry>(Math.Min(pageSize, header.FactCount));
            var count = 0;
            var hasMore = false;

            await foreach (var fact in facts.ReadAsync(ct, after, pageSize + 1).ConfigureAwait(false))
            {
                if (count == pageSize)
                {
                    hasMore = true;
                    break;
                }

                count++;
                var target = Decode(fact.Bytes.Span, FitzJsonContext.Default.OperationalTarget);

                if (fact.Name != IndexFact(target))
                    throw new InvalidDataException("A Fitz operational index key does not match its target.");

                if (target.Scope != scope)
                    throw new InvalidDataException("A Fitz operational index contains a target from another scope.");

                targets.Add(new OperationalTargetEntry(target, fact.Name));
            }

            if (after is null && !hasMore)
                header.RequireFactCount(count);

            return new OperationalTargetPage([.. targets], header.FactCount, hasMore);
        }
        catch (Exception exception) when (FitzOperationalFrames.IsSizeRefusal(exception))
        {
            throw OperationalJournalSizeException.Refused(exception);
        }
    }

    static FitzOperationalFacts.Head ReadIndexHead(KvFound found)
    {
        var head = FitzOperationalFacts.ReadHead(found.Value);

        return head.Body.IsEmpty && head.FactCount > 0
            ? head
            : throw new InvalidDataException("The Fitz operational index head is invalid.");
    }

    async ValueTask AddIndexAsync(OperationalTarget target, CancellationToken ct)
    {
        using var writeGate = await _indexWrites.EnterAsync(ct).ConfigureAwait(false);
        var key = IndexKey(target.Scope);
        _ = await WriteAsync(IndexRoute(target.Scope), target.Identity, async (tx, frameSize) =>
        {
            var result = await tx.GetAsync(key, ct).ConfigureAwait(false);
            var facts = new FitzOperationalFacts(tx, key, frameSize);
            var name = IndexFact(target);
            var count = 0;

            if (result is KvFound found)
            {
                count = ReadIndexHead(found).FactCount;

                if (await facts.ContainsAsync(name, ct).ConfigureAwait(false))
                    return false;
            }

            await facts.InsertAsync(name,
                JsonSerializer.SerializeToUtf8Bytes(target, FitzJsonContext.Default.OperationalTarget), ct)
                .ConfigureAwait(false);
            await facts.WriteHeadAsync(ReadOnlyMemory<byte>.Empty, checked(count + 1), ct).ConfigureAwait(false);
            return true;
        }, ct, sharedIndex: true).ConfigureAwait(false);
    }
}
