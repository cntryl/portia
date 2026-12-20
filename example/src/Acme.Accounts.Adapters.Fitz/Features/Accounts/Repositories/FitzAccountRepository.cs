using System.Collections.Generic;
using System.Linq;

namespace Acme.Accounts.Adapters.Fitz.Features.Accounts.Repositories;

/// <summary>Fitz KV repository that commits account data and projector checkpoints in one transaction.</summary>
public sealed class FitzAccountRepository : FitzKvProjectionStore, IAccountProjectionView,
    IAccountProjectionRepository
{
    const string Format = "accounts-projection-v1";
    readonly FitzKvProjectionTable<Uuid, AccountProjectionEntry> _balances;

    /// <summary>Creates the projection repository for one configured Fitz KV base route.</summary>
    public FitzAccountRepository(IKvClient client, string route)
        : base(client, route, AccountsPortiaExtensions.BalanceProjection)
    {
        _balances = new(this, static account => FitzKvProjectionKey.Text("account", account.ToString()),
            Format, AccountsJsonContext.Default.AccountProjectionEntry,
            static (account, entry) => entry.Balance?.AccountId == account
                && entry.History is { Opening.Stream: not null, Latest.Stream: not null },
            IAccountProjectionRepository.MaxBatchSize);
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
            return await _balances.ReadSnapshotAsync(identity, account, ct).ConfigureAwait(false);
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
            var (checkpoint, source) = await ReadProgressAsync(transaction, identity, ct).ConfigureAwait(false);

            if (source is null && checkpoint != ProjectionCheckpoint.Start)
            {
                return RequestError.Unavailable("The balance projection is missing source evidence. Rebuild into a new projection generation.");
            }

            return Result<AccountProjectionEntry?>.Success(await _balances.ReadAsync(transaction, account, ct).ConfigureAwait(false));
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
