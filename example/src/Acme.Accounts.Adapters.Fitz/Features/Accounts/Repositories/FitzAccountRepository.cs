using System.Collections.Generic;
using System.Linq;

namespace Acme.Accounts.Adapters.Fitz.Features.Accounts.Repositories;

/// <summary>Fitz KV repository that commits account data and projector checkpoints in one transaction.</summary>
public sealed class FitzAccountRepository : FitzKvProjectionStore, IAccountProjectionView,
    IAccountProjectionRepository
{
    const string Format = "accounts-projection-v1";
    readonly FitzKvProjectionTable<Uuid, AccountProjectionEntry> _balances;

    /// <summary>Creates the versioned projection repository for one configured Fitz KV base route.</summary>
    public FitzAccountRepository(IKvClient client, string route, ProjectorIdentity projection)
        : base(client, route, projection)
    {
        _balances = new(this, static account => FitzKvProjectionKey.Text("account", account.ToString()),
            Format, AccountsJsonContext.Default.AccountProjectionEntry,
            static (account, entry) => entry.Balance?.AccountId == account
                && entry.History is { Opening.Stream: not null, Latest.Stream: not null },
            IAccountProjectionRepository.MaxBatchSize);
    }

    /// <summary>Reads the account and its checkpoint from the compatible published generation.</summary>
    public async ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        try
        {
            return await ReadServingAsync<ProjectionSnapshot<AccountProjectionEntry?>>(identity,
                async (transaction, pinned, token) =>
                {
                    var (checkpoint, source) = await ReadProgressAsync(transaction, pinned, token).ConfigureAwait(false);
                    var value = await _balances.ReadAsync(transaction, account, token).ConfigureAwait(false);
                    return new ProjectionSnapshot<AccountProjectionEntry?>(value, pinned, checkpoint, source);
                }, ct).ConfigureAwait(false);
        }
        catch (FitzKvProjectionFormatException failure)
        {
            return RequestError.Unavailable(failure.Message);
        }
        catch (Exception error) when (Retryability.IsRetryable(error) || error is TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            return RequestError.Unavailable("The balance store is temporarily unavailable.");
        }
    }

    /// <summary>Inspects an exact generation without making it available to ordinary readers.</summary>
    public ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadGenerationAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    ) => _balances.ReadSnapshotAsync(identity, account, ct);

    /// <summary>Reads the published account evidence required for a verified balance.</summary>
    public async ValueTask<Result<AccountProjectionEntry?>> ReadBalanceAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        var snapshot = await ReadAsync(identity, account, ct).ConfigureAwait(false);

        if (!snapshot.IsSuccess)
            return snapshot.Error;

        if (snapshot.Value.Source is null && snapshot.Value.Checkpoint != ProjectionCheckpoint.Start)
            return RequestError.Unavailable("The balance projection is missing source evidence. Rebuild into a new projection generation.");

        return Result<AccountProjectionEntry?>.Success(snapshot.Value.Model);
    }

    /// <inheritdoc />
    public async ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        ProjectionWriteBatch batch,
        Uuid accountId,
        CancellationToken ct
    )
    {
        var entry = await batch.Writer(_balances).GetAsync(accountId, ct).ConfigureAwait(false);
        return (entry?.Balance, entry?.History);
    }

    /// <inheritdoc />
    public ValueTask SaveAsync(ProjectionWriteBatch batch, AccountReadModel account, AccountProjectionHistory history, CancellationToken ct) =>
        batch.Writer(_balances).PutAsync(account.AccountId, new(account, history), ct);

    /// <inheritdoc />
    public async ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(
        ProjectionWriteBatch batch,
        IReadOnlySet<Uuid> accountIds,
        CancellationToken ct
    ) => (await batch.Writer(_balances).GetManyAsync(accountIds, ct).ConfigureAwait(false)).ToDictionary();

    /// <inheritdoc />
    public ValueTask SaveBatchAsync(ProjectionWriteBatch batch, IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct) =>
        batch.Writer(_balances).PutManyAsync(updates.Select(static entry => KeyValuePair.Create(entry.Balance.AccountId, entry)).ToArray(), ct);
}
