namespace Portia.Accounts;

/// <summary>Fitz KV repository that commits account data and projector checkpoints in one transaction.</summary>
public sealed class FitzAccountRepository : FitzKvProjectionStore, IAccountProjectionView,
    IAccountProjectionRepository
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
            var source = await transaction.GetAsync(SourceKey, ct).ConfigureAwait(false);
            var value = await transaction.GetAsync(Key(account), ct).ConfigureAwait(false);
            return new AccountProjectionSnapshot(checkpoint, value is KvFound balance ? Decode(balance.Value) : null,
                source is KvFound evidence ? DecodeSource(evidence.Value) : null);
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            return RequestError.Unavailable("The balance store is temporarily unavailable.");
        }
    }

    internal static bool IsUnavailable(Exception error) =>
        error is FitzException { RequestWasNotSent: true } or TimeoutException;

    /// <inheritdoc />
    public async ValueTask<AccountReadModel?> GetForUpdateAsync(Uuid accountId, CancellationToken ct) =>
        Decode(await ReadBatchValueAsync(Key(accountId), ct).ConfigureAwait(false));

    /// <inheritdoc />
    public async ValueTask<(ProjectionCheckpoint Checkpoint, AccountProjectionSource? Source)> GetProgressAsync(
        CheckpointIdentity identity,
        CancellationToken ct
    )
    {
        var checkpoint = await ReadCheckpointAsync(Transaction, identity, ct).ConfigureAwait(false);
        var source = DecodeSource(await ReadBatchValueAsync(SourceKey, ct).ConfigureAwait(false));
        return (checkpoint, source);
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(AccountReadModel account, AccountProjectionSource source, CancellationToken ct)
    {
        await WriteBatchValueAsync(Key(account.AccountId),
            JsonSerializer.SerializeToUtf8Bytes(account, AccountsJsonContext.Default.AccountReadModel), ct).ConfigureAwait(false);
        await WriteBatchValueAsync(SourceKey,
            JsonSerializer.SerializeToUtf8Bytes(source, AccountsJsonContext.Default.AccountProjectionSource), ct).ConfigureAwait(false);
    }

    static readonly byte[] SourceKey = "source"u8.ToArray();

    static AccountProjectionSource? DecodeSource(ReadOnlyMemory<byte>? data) => data is { } bytes
        ? JsonSerializer.Deserialize(bytes.Span, AccountsJsonContext.Default.AccountProjectionSource)
        : null;

    static AccountReadModel? Decode(ReadOnlyMemory<byte>? data) => data is { } bytes
        ? JsonSerializer.Deserialize(bytes.Span, AccountsJsonContext.Default.AccountReadModel)
        : null;

    static ReadOnlyMemory<byte> Key(Uuid accountId) => Encoding.UTF8.GetBytes("account\0" + accountId);
}
