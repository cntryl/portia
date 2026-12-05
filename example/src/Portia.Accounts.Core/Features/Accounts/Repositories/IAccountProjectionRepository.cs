namespace Portia.Accounts.Core.Features.Accounts.Repositories;

/// <summary>Repository writes performed by the pure account projector.</summary>
public interface IAccountProjectionRepository
{
    /// <summary>Reads the balance and its source evidence in the current projection transaction.</summary>
    ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        Uuid accountId,
        CancellationToken ct
    );

    /// <summary>Writes the updated balance and its source evidence in the same projection transaction.</summary>
    ValueTask SaveAsync(AccountReadModel account, AccountProjectionHistory history, CancellationToken ct);
}
