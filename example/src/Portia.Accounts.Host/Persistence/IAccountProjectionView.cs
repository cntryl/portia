namespace Portia.Accounts.Host.Persistence;

interface IAccountProjectionView
{
    ValueTask<Result<AccountProjectionSnapshot>> ReadAsync(CheckpointIdentity identity, Uuid account, CancellationToken ct);
}
