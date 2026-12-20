using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;

namespace Acme.Accounts.Adapters.Fitz.Features.Accounts.Repositories;

/// <summary>Fitz KV repository that commits account data and projector checkpoints in one transaction.</summary>
public sealed class FitzAccountRepository : FitzKvProjectionStore, IAccountProjectionView,
    IAccountProjectionRepository, IProjectionSourceStore
{
    /// <summary>Creates the projection repository for one configured Fitz KV base route.</summary>
    public FitzAccountRepository(IKvClient client, string route)
        : base(client, route, AccountsPortiaExtensions.ProjectorName)
    {
    }

    /// <summary>Reads the account and its checkpoint from one committed projection snapshot.</summary>
    public async ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        try
        {
            await using var transaction = await BeginReadAsync(identity, ct).ConfigureAwait(false);
            var checkpoint = await ReadCheckpointAsync(transaction, identity, ct).ConfigureAwait(false);
            var source = await ReadSourceAsync(transaction, ct).ConfigureAwait(false);
            var entry = await ReadEntryAsync(transaction, account, ct).ConfigureAwait(false);
            return new ProjectionSnapshot<AccountProjectionEntry?>(entry, identity, checkpoint, source);
        }
        catch (UnsupportedProjectionFormatException error)
        {
            return RequestError.Unavailable(error.Message);
        }
        catch (Exception error) when (Retryability.IsRetryable(error) || error is TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            return RequestError.Unavailable("The balance store is temporarily unavailable.");
        }
    }

    /// <summary>Reads only the account evidence required for a verified balance.</summary>
    public async ValueTask<Result<AccountProjectionEntry?>> ReadBalanceAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        try
        {
            await using var transaction = await BeginReadAsync(identity, ct).ConfigureAwait(false);

            if (await transaction.GetAsync(SourceKey, ct).ConfigureAwait(false) is KvFound source)
                _ = Decode(source.Value, AccountsJsonContext.Default.DomainEventPosition);
            else if (await ReadCheckpointAsync(transaction, identity, ct).ConfigureAwait(false) != ProjectionCheckpoint.Start)
                throw new UnsupportedProjectionFormatException();

            return Result<AccountProjectionEntry?>.Success(await ReadEntryAsync(transaction, account, ct).ConfigureAwait(false));
        }
        catch (UnsupportedProjectionFormatException error)
        {
            return RequestError.Unavailable(error.Message);
        }
        catch (Exception error) when (Retryability.IsRetryable(error) || error is TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            return RequestError.Unavailable("The balance store is temporarily unavailable.");
        }
    }

    /// <inheritdoc />
    public async ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        ProjectionWriteBatch batch,
        Uuid accountId,
        CancellationToken ct
    )
    {
        var entry = await LoadEntryAsync(batch, accountId, ct).ConfigureAwait(false);
        return (entry?.Balance, entry?.History);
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

        var source = await ReadSourceAsync(transaction, ct).ConfigureAwait(false);
        return source is null && checkpoint != ProjectionCheckpoint.Start
            ? throw new UnsupportedProjectionFormatException()
            : source;
    }

    /// <inheritdoc />
    public ValueTask StageCheckpointSourceAsync(ProjectionWriteBatch batch, DomainEventPosition source, CancellationToken ct) =>
        WriteBatchValueAsync(batch, SourceKey, Encode(source, AccountsJsonContext.Default.DomainEventPosition), ct);

    /// <inheritdoc />
    public ValueTask SaveAsync(ProjectionWriteBatch batch, AccountReadModel account, AccountProjectionHistory history, CancellationToken ct) =>
        WriteEntryAsync(batch, new AccountProjectionEntry(account, history), ct);

    /// <inheritdoc />
    public async ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(ProjectionWriteBatch batch, IReadOnlySet<Uuid> accountIds, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(accountIds.Count, IAccountProjectionRepository.MaxBatchSize);
        var loaded = new Dictionary<Uuid, AccountProjectionEntry>(accountIds.Count);

        foreach (var id in accountIds)
        {
            if (await LoadEntryAsync(batch, id, ct).ConfigureAwait(false) is { } entry)
                loaded.Add(id, entry);
        }

        return loaded;
    }

    /// <inheritdoc />
    public async ValueTask SaveBatchAsync(ProjectionWriteBatch batch, IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(updates.Count, IAccountProjectionRepository.MaxBatchSize);

        foreach (var entry in updates)
            await WriteEntryAsync(batch, entry, ct).ConfigureAwait(false);
    }

    static ReadOnlySpan<byte> Format => "accounts-projection-v1\0"u8;
    static readonly byte[] SourceKey = "source"u8.ToArray();

    static async ValueTask<DomainEventPosition?> ReadSourceAsync(IKvTransaction transaction, CancellationToken ct)
    {
        if (await transaction.GetAsync(SourceKey, ct).ConfigureAwait(false) is KvFound source)
            return Decode(source.Value, AccountsJsonContext.Default.DomainEventPosition);

        return null;
    }

    static async ValueTask<AccountProjectionEntry?> ReadEntryAsync(IKvTransaction transaction, Uuid account, CancellationToken ct) =>
        await transaction.GetAsync(Key(account), ct).ConfigureAwait(false) is KvFound found
            ? DecodeEntry(account, found.Value) : null;

    async ValueTask<AccountProjectionEntry?> LoadEntryAsync(ProjectionWriteBatch batch, Uuid id, CancellationToken ct) =>
        await ReadBatchValueAsync(batch, Key(id), ct).ConfigureAwait(false) is { } data ? DecodeEntry(id, data) : null;

    static AccountProjectionEntry DecodeEntry(Uuid id, ReadOnlyMemory<byte> data)
    {
        var entry = Decode(data, AccountsJsonContext.Default.AccountProjectionEntry);

        if (entry.Balance?.AccountId != id || entry.History is not { Opening.Stream: not null, Latest.Stream: not null })
            throw new UnsupportedProjectionFormatException();

        return entry;
    }

    ValueTask WriteEntryAsync(ProjectionWriteBatch batch, AccountProjectionEntry entry, CancellationToken ct) =>
        WriteBatchValueAsync(batch, Key(entry.Balance.AccountId), Encode(entry, AccountsJsonContext.Default.AccountProjectionEntry), ct);

    static T Decode<T>(ReadOnlyMemory<byte> data, JsonTypeInfo<T> type) where T : class
    {
        if (!data.Span.StartsWith(Format))
            throw new UnsupportedProjectionFormatException();

        try
        {
            return JsonSerializer.Deserialize(data.Span[Format.Length..], type) ?? throw new UnsupportedProjectionFormatException();
        }
        catch (JsonException error)
        {
            throw new UnsupportedProjectionFormatException(error);
        }
    }

    static byte[] Encode<T>(T value, JsonTypeInfo<T> type)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, type);
        var encoded = new byte[Format.Length + json.Length];
        Format.CopyTo(encoded);
        json.CopyTo(encoded.AsSpan(Format.Length));
        return encoded;
    }

    static ReadOnlyMemory<byte> Key(Uuid accountId) => Encoding.UTF8.GetBytes("account\0" + accountId);

    sealed class UnsupportedProjectionFormatException(Exception? cause = null)
        : InvalidOperationException("The Fitz Accounts projection has an unsupported format. Rebuild it in a new generation.", cause);
}
