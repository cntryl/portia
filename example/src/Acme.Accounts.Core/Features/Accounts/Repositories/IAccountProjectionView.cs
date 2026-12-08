namespace Acme.Accounts.Core.Features.Accounts.Repositories;

/// <summary>Read operations for the Accounts balance projection.</summary>
public interface IAccountProjectionView
{
    /// <summary>Reads a balance and its projection snapshot evidence.</summary>
    ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    );

    /// <summary>Reads one balance and its projection evidence.</summary>
    ValueTask<Result<AccountProjectionEntry?>> ReadBalanceAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    );
}
