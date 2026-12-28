using System.Linq;

using System.Text;

namespace Cntryl.Portia;

/// <summary>
///     An in-memory <see cref="IKvClient" /> for the Fitz KV adapter tests, with injectable failures at
///     every point the adapters have to clean up after: the staged put, the commit, the rollback that
///     follows a failure, and the transaction's own disposal.
/// </summary>
public sealed class FakeKvClient : IKvClient
{
    public Dictionary<string, byte[]> Committed { get; } = [with(StringComparer.Ordinal)];

    public List<FakeKvTransaction> Transactions { get; } = [];

    public List<int> BatchRequestCounts { get; } = [];

    /// <summary>Runs once after the next batched read has its values, as a commit by another worker would.</summary>
    public Func<Task>? AfterBatch { get; set; }

    public Exception? PutFailure { get; set; }

    public Func<string, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, Exception?>? RefuseWrite { get; set; }

    public Exception? GetFailure { get; set; }

    public Func<Exception?>? OnGet { get; set; }

    public Exception? BeginFailure { get; set; }

    public Func<string, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, ValueTask>? BeforePut { get; set; }

    public CancellationTokenSource? CancelDuringGet { get; set; }

    public Exception? CommitFailure { get; set; }

    public Exception? CommitAcknowledgementFailure { get; set; }

    public Exception? RollbackFailure { get; set; }

    public Exception? DisposeFailure { get; set; }

    public List<CancellationToken> RollbackTokens { get; } = [];

    public FakeKvTransaction LastTransaction => Transactions[^1];

    /// <summary>
    ///     Routes currently held by an undisposed ReadWrite transaction. Fitz KV locks a whole resource
    ///     at BEGIN for a ReadWrite transaction's lifetime, so a second writer is rejected rather than
    ///     queued — modeled here so a test can see two components contending for one resource.
    /// </summary>
    public HashSet<string> WriteLocks { get; } = [with(StringComparer.Ordinal)];

    public Task<IKvTransaction> BeginAsync(
        string route,
        KvMode mode = KvMode.ReadWrite,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();

        if (BeginFailure is { } failure)
            return Task.FromException<IKvTransaction>(failure);

        lock (WriteLocks)
        {
            if (mode == KvMode.ReadWrite && !WriteLocks.Add(route))
            {
                return Task.FromException<IKvTransaction>(new KvException(
                    $"'{route}' is locked by another read-write transaction.", "TX_CONFLICT",
                    domainCode: FitzErrorCodes.KvIsolationConflict));
            }
        }

        var transaction = new FakeKvTransaction(this, route, mode);
        lock (Transactions)
        {
            Transactions.Add(transaction);
        }
        return Task.FromResult<IKvTransaction>(transaction);
    }

    public async Task<IReadOnlyList<KvGetResult>> GetBatchAsync(
        IReadOnlyList<KvGetBatchRequest> requests,
        CancellationToken ct = default
    )
    {
        BatchRequestCounts.Add(requests.Count);
        var results = new List<KvGetResult>(requests.Count);

        foreach (var request in requests)
        {
            await using var transaction = await BeginAsync(request.Route, KvMode.ReadOnly, ct)
                .ConfigureAwait(false);
            results.Add(await transaction.GetAsync(request.Key, ct).ConfigureAwait(false));
        }

        if (AfterBatch is { } after)
        {
            AfterBatch = null;
            await after().ConfigureAwait(false);
        }

        return results;
    }

    public Task<KvSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>Reads a committed value by its key bytes, as the adapters encode them.</summary>
    public byte[]? Read(ReadOnlyMemory<byte> key)
    {
        lock (Committed)
        {
            return Committed.GetValueOrDefault(Encoding.UTF8.GetString(key.Span));
        }
    }
}

/// <summary>One transaction opened against <see cref="FakeKvClient" />.</summary>
public sealed class FakeKvTransaction(FakeKvClient client, string route, KvMode mode)
    : IKvTransaction
{
    readonly Dictionary<string, byte[]?> _staged = [with(StringComparer.Ordinal)];

    public string Route => route;

    public KvDurability? Durability { get; private set; }

    public KvMode Mode => mode;

    public int Commits { get; private set; }

    public int Rollbacks { get; private set; }

    public int Disposals { get; private set; }

    public Task<KvGetResult> GetAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default)
    {
        if ((client.GetFailure ?? client.OnGet?.Invoke()) is { } failure)
            return Task.FromException<KvGetResult>(failure);

        client.CancelDuringGet?.Cancel();
        ct.ThrowIfCancellationRequested();
        var name = Encoding.UTF8.GetString(key.Span);

        if (_staged.TryGetValue(name, out var staged))
            return Task.FromResult<KvGetResult>(staged is null ? KvNotFound.Instance : new KvFound(staged));

        lock (client.Committed)
        {
            return Task.FromResult<KvGetResult>(client.Committed.TryGetValue(name, out var committed)
                ? new KvFound(committed)
                : KvNotFound.Instance);
        }
    }

    public async Task PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (client.BeforePut is { } beforePut)
            await beforePut(Route, key, value).ConfigureAwait(false);

        if ((client.PutFailure ?? client.RefuseWrite?.Invoke(Route, key, value)) is { } failure)
        {
            throw failure;
        }

        _staged[Encoding.UTF8.GetString(key.Span)] = value.ToArray();
    }

    public Task InsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
        PutAsync(key, value, ct);

    public Task DeleteAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default)
    {
        _staged[Encoding.UTF8.GetString(key.Span)] = null;
        return Task.CompletedTask;
    }

    public Task DeleteRangeAsync(
        ReadOnlyMemory<byte> startKey,
        ReadOnlyMemory<byte> endKey,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        var start = Encoding.UTF8.GetString(startKey.Span);
        var end = Encoding.UTF8.GetString(endKey.Span);
        string[] keys;

        lock (client.Committed)
        {
            keys = client.Committed.Keys.Union(_staged.Keys, StringComparer.Ordinal)
                .Where(key => StringComparer.Ordinal.Compare(key, start) >= 0
                              && StringComparer.Ordinal.Compare(key, end) < 0).ToArray();
        }

        foreach (var key in keys)
            _staged[key] = null;

        return Task.CompletedTask;
    }

    public Task<KvScanResult> ScanAsync(KvScanQuery query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var start = query.StartKey is { } first ? Encoding.UTF8.GetString(first.Span) : null;
        var end = query.EndKey is { } last ? Encoding.UTF8.GetString(last.Span) : null;
        var limit = query.Limit is { } size ? (int)Math.Min(size, int.MaxValue) : int.MaxValue;
        var pairs = new List<KvPair>();

        lock (client.Committed)
        {
            var keys = new List<string>(client.Committed.Count + _staged.Count);

            foreach (var key in client.Committed.Keys)
            {
                if (!_staged.ContainsKey(key) && InRange(key))
                    keys.Add(key);
            }

            foreach (var (key, value) in _staged)
            {
                if (value is not null && InRange(key))
                    keys.Add(key);
            }

            keys.Sort(StringComparer.Ordinal);

            if (query.Reverse)
                keys.Reverse();

            for (var index = 0; index < Math.Min(limit, keys.Count); index++)
            {
                var key = keys[index];
                var value = _staged.TryGetValue(key, out var staged) ? staged! : client.Committed[key];
                pairs.Add(new KvPair(Encoding.UTF8.GetBytes(key), value));
            }

            return Task.FromResult(new KvScanResult(pairs, keys.Count > limit));
        }

        bool InRange(string key) =>
            (start is null || StringComparer.Ordinal.Compare(key, start) >= (query.StartExclusive ? 1 : 0))
            && (end is null || StringComparer.Ordinal.Compare(key, end) < 0);
    }

    public Task CommitAsync(KvDurability durability, CancellationToken ct = default)
    {
        Durability = durability;
        Commits++;

        if (client.CommitFailure is { } failure)
        {
            return Task.FromException(failure);
        }



        lock (client.Committed)
        {
            foreach (var (key, value) in _staged)
            {
                if (value is null)
                    _ = client.Committed.Remove(key);
                else
                    client.Committed[key] = value;
            }
        }

        _staged.Clear();
        return client.CommitAcknowledgementFailure is { } lost ? Task.FromException(lost) : Task.CompletedTask;
    }

    public Task RollbackAsync(CancellationToken ct = default)
    {
        Rollbacks++;
        client.RollbackTokens.Add(ct);
        _staged.Clear();
        return client.RollbackFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposals++;

        if (mode == KvMode.ReadWrite)
        {
            lock (client.WriteLocks)
            {
                _ = client.WriteLocks.Remove(route);
            }
        }

        return client.DisposeFailure is { } failure
            ? ValueTask.FromException(failure)
            : ValueTask.CompletedTask;
    }
}
