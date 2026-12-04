namespace Portia.Accounts;

/// <summary>Fitz KV repository that commits account data and projector checkpoints in one transaction.</summary>
public sealed class FitzAccountRepository : FitzKvProjectionStore, IAccountProjectionView,
    IAccountProjectionRepository, IProjectionSourceStore
{
    /// <summary>Creates the projection repository for one configured Fitz KV base route.</summary>
    public FitzAccountRepository(IKvClient client, string route)
        : base(client, route, AccountFeature.ProjectorName)
    {
    }

    /// <summary>Reads the account and its checkpoint from one committed projection snapshot.</summary>
    public async ValueTask<Result<AccountProjectionSnapshot>> ReadAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        try
        {
            await using var transaction = await BeginReadAsync(identity, ct).ConfigureAwait(false);
            var checkpoint = await ReadCheckpointAsync(transaction, identity, ct).ConfigureAwait(false);
            var source = await transaction.GetAsync(SourceKey, ct).ConfigureAwait(false) is KvFound evidence
                ? DecodeSource(evidence.Value)
                : null;

            if (await transaction.GetAsync(Key(account), ct).ConfigureAwait(false) is not KvFound balance)
                return new AccountProjectionSnapshot(checkpoint, null, source, null);

            var history = await transaction.GetAsync(HistoryKey(account), ct).ConfigureAwait(false);
            return new AccountProjectionSnapshot(checkpoint, Decode(balance.Value), source,
                history is KvFound proof ? DecodeHistory(proof.Value) : null);
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            return RequestError.Unavailable("The balance store is temporarily unavailable.");
        }
    }

    internal static bool IsUnavailable(Exception error) =>
        Retryability.IsRetryable(error) || error is TimeoutException;

    /// <inheritdoc />
    public async ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        Uuid accountId,
        CancellationToken ct
    )
    {
        var balance = Decode(await ReadBatchValueAsync(Key(accountId), ct).ConfigureAwait(false));
        return balance is null
            ? (null, null)
            : (balance, DecodeHistory(await ReadBatchValueAsync(HistoryKey(accountId), ct).ConfigureAwait(false)));
    }

    /// <inheritdoc />
    public async ValueTask<DomainEventPosition?> ReadCheckpointSourceAsync(
        ProjectionBatchContext context,
        CancellationToken ct
    )
    {
        await using var transaction = await BeginReadAsync(context.Identity, ct).ConfigureAwait(false);
        var checkpoint = await ReadCheckpointAsync(transaction, context.Identity, ct).ConfigureAwait(false);

        if (checkpoint != context.Checkpoint)
            throw new ProjectionConcurrencyException("The account projection checkpoint changed. Reload progress before replay.");

        return await transaction.GetAsync(SourceKey, ct).ConfigureAwait(false) is KvFound source
            ? DecodeSource(source.Value)
            : null;
    }

    /// <inheritdoc />
    public ValueTask StageCheckpointSourceAsync(DomainEventPosition source, CancellationToken ct) =>
        WriteBatchValueAsync(SourceKey,
            JsonSerializer.SerializeToUtf8Bytes(source, AccountsJsonContext.Default.DomainEventPosition), ct);

    /// <inheritdoc />
    public async ValueTask SaveAsync(AccountReadModel account, AccountProjectionHistory history, CancellationToken ct)
    {
        await WriteBatchValueAsync(Key(account.AccountId),
            JsonSerializer.SerializeToUtf8Bytes(account, AccountsJsonContext.Default.AccountReadModel), ct).ConfigureAwait(false);
        await WriteBatchValueAsync(HistoryKey(account.AccountId),
            JsonSerializer.SerializeToUtf8Bytes(history, AccountsJsonContext.Default.AccountProjectionHistory), ct).ConfigureAwait(false);
    }

    static readonly byte[] SourceKey = "source"u8.ToArray();

    static DomainEventPosition? DecodeSource(ReadOnlyMemory<byte> data) =>
        JsonSerializer.Deserialize(data.Span, AccountsJsonContext.Default.DomainEventPosition);

    static AccountProjectionHistory? DecodeHistory(ReadOnlyMemory<byte>? data) => data is { } bytes
        ? JsonSerializer.Deserialize(bytes.Span, AccountsJsonContext.Default.AccountProjectionHistory)
        : null;

    static AccountReadModel? Decode(ReadOnlyMemory<byte>? data) => data is { } bytes
        ? JsonSerializer.Deserialize(bytes.Span, AccountsJsonContext.Default.AccountReadModel)
        : null;

    static ReadOnlyMemory<byte> Key(Uuid accountId) => Encoding.UTF8.GetBytes("account\0" + accountId);

    static ReadOnlyMemory<byte> HistoryKey(Uuid accountId) => Encoding.UTF8.GetBytes("account-source\0" + accountId);
}
