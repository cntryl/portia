namespace Portia.Accounts.Host.Persistence;

interface IAccountProjectionView
{
    ValueTask<Result<AccountProjectionSnapshot>> ReadAsync(CheckpointIdentity identity, Uuid account, CancellationToken ct);

    async ValueTask<Result<AccountProjectionEntry?>> ReadBalanceAsync(CheckpointIdentity identity, Uuid account, CancellationToken ct)
    {
        var snapshot = await ReadAsync(identity, account, ct).ConfigureAwait(false);
        return snapshot.IsSuccess ? snapshot.Value.ForBalanceRead() : snapshot.Error;
    }
}
