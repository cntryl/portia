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

    public Exception? PutFailure { get; set; }

    public Exception? GetFailure { get; set; }

    public CancellationTokenSource? CancelDuringGet { get; set; }

    public Exception? CommitFailure { get; set; }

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
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (mode == KvMode.ReadWrite && !WriteLocks.Add(route))
        {
            return Task.FromException<IKvTransaction>(new KvException(
                $"'{route}' is locked by another read-write transaction.", "TX_CONFLICT",
                domainCode: FitzErrorCodes.KvIsolationConflict));
        }

        var transaction = new FakeKvTransaction(this, route, mode);
        Transactions.Add(transaction);
        return Task.FromResult<IKvTransaction>(transaction);
    }

    public async Task<IReadOnlyList<KvGetResult>> GetBatchAsync(
        IReadOnlyList<KvGetBatchRequest> requests,
        CancellationToken cancellationToken = default
    )
    {
        BatchRequestCounts.Add(requests.Count);
        var results = new List<KvGetResult>(requests.Count);

        foreach (var request in requests)
        {
            await using var transaction = await BeginAsync(request.Route, KvMode.ReadOnly, cancellationToken)
                .ConfigureAwait(false);
            results.Add(await transaction.GetAsync(request.Key, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    public Task<KvSubscription> SubscribeAsync(string pattern, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Reads a committed value by its key bytes, as the adapters encode them.</summary>
    public byte[]? Read(ReadOnlyMemory<byte> key) =>
        Committed.GetValueOrDefault(Encoding.UTF8.GetString(key.Span));
}

/// <summary>One transaction opened against <see cref="FakeKvClient" />.</summary>
public sealed class FakeKvTransaction(FakeKvClient client, string route, KvMode mode)
    : IKvTransaction
{
    readonly Dictionary<string, byte[]> _staged = [with(StringComparer.Ordinal)];

    public string Route => route;

    public KvDurability? Durability { get; private set; }

    public KvMode Mode => mode;

    public int Commits { get; private set; }

    public int Rollbacks { get; private set; }

    public int Disposals { get; private set; }

    public Task<KvGetResult> GetAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default)
    {
        if (client.GetFailure is { } failure)
            return Task.FromException<KvGetResult>(failure);

        client.CancelDuringGet?.Cancel();
        ct.ThrowIfCancellationRequested();
        var name = Encoding.UTF8.GetString(key.Span);
        return Task.FromResult<KvGetResult>(_staged.TryGetValue(name, out var staged)
            ? new KvFound(staged)
            : client.Committed.TryGetValue(name, out var committed)
                ? new KvFound(committed)
                : KvNotFound.Instance);
    }

    public Task PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default)
    {
        if (client.PutFailure is { } failure)
        {
            return Task.FromException(failure);
        }

        _staged[Encoding.UTF8.GetString(key.Span)] = value.ToArray();
        return Task.CompletedTask;
    }

    public Task InsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
        PutAsync(key, value, ct);

    public Task DeleteAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default)
    {
        _ = _staged.Remove(Encoding.UTF8.GetString(key.Span));
        return Task.CompletedTask;
    }

    public Task DeleteRangeAsync(
        ReadOnlyMemory<byte> startKey,
        ReadOnlyMemory<byte> endKey,
        CancellationToken ct = default
    ) => throw new NotSupportedException();

    public Task<KvScanResult> ScanAsync(KvScanQuery query, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task CommitAsync(KvDurability durability, CancellationToken ct = default)
    {
        Durability = durability;
        Commits++;

        if (client.CommitFailure is { } failure)
        {
            return Task.FromException(failure);
        }



        foreach (var (key, value) in _staged)
            client.Committed[key] = value;

        _staged.Clear();
        return Task.CompletedTask;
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
            _ = client.WriteLocks.Remove(route);

        return client.DisposeFailure is { } failure
            ? ValueTask.FromException(failure)
            : ValueTask.CompletedTask;
    }
}
