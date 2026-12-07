namespace Portia.Accounts.Host.Persistence;

interface IAccountProjectionView
{
    ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadAsync(CheckpointIdentity identity, Uuid account, CancellationToken ct);

    ValueTask<Result<AccountProjectionEntry?>> ReadBalanceAsync(CheckpointIdentity identity, Uuid account, CancellationToken ct);
}
