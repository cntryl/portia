using System.Collections.Generic;

namespace Acme.Accounts.Core.Features.Accounts.Repositories;

/// <summary>Repository writes performed by the pure account projector.</summary>
public interface IAccountProjectionRepository
{
    /// <summary>The maximum number of accounts read or written in one bulk operation.</summary>
    const int MaxBatchSize = 512;

    /// <summary>Reads the balance and its source evidence in the current projection transaction.</summary>
    ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        ProjectionWriteBatch batch,
        Uuid accountId,
        CancellationToken ct
    );

    /// <summary>Writes the updated balance and its source evidence in the same projection transaction.</summary>
    ValueTask SaveAsync(ProjectionWriteBatch batch, AccountReadModel account, AccountProjectionHistory history, CancellationToken ct);

    /// <summary>Loads balances and their opening and latest posting evidence in the active batch.</summary>
    /// <remarks>The handler owns the returned dictionary. Missing or incomplete entries are absent.</remarks>
    ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(ProjectionWriteBatch batch, IReadOnlySet<Uuid> accountIds, CancellationToken ct);

    /// <summary>Stages one updated balance and its evidence per distinct account in the active batch.</summary>
    ValueTask SaveBatchAsync(ProjectionWriteBatch batch, IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct);
}
