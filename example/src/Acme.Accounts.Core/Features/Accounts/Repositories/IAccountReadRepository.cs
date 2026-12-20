namespace Acme.Accounts.Core.Features.Accounts.Repositories;

/// <summary>Query-side repository for the account projection.</summary>
public interface IAccountReadRepository
{
    /// <summary>Reads the account and advisory freshness for the projection snapshot it came from.</summary>
    ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ReadWithFreshnessAsync(
        TenantId tenant,
        Uuid accountId,
        CancellationToken ct
    );

    /// <summary>Reads a caught-up balance for advisory validation or reports that the balance is unavailable.</summary>
    ValueTask<Result<AccountReadModel>> ReadCaughtUpAsync(TenantId tenant, Uuid accountId, CancellationToken ct);

    /// <summary>Reads a projected account or reports why the read cannot be answered.</summary>
    ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct);
}
