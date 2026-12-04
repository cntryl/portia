namespace Portia.Accounts;

/// <summary>Query-side repository for the account projection.</summary>
public interface IAccountReadRepository
{
    /// <summary>Reads a projected account or reports why the read cannot be answered.</summary>
    ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct);
}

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

/// <summary>Identifies the ends of the append-only history represented by an account balance.</summary>
/// <param name="Opening">The source record that opened this account.</param>
/// <param name="Latest">The latest source record that changed the balance.</param>
public sealed record AccountProjectionHistory(DomainEventPosition Opening, DomainEventPosition Latest);
