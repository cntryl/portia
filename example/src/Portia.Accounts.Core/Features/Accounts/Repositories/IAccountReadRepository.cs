namespace Portia.Accounts.Core.Features.Accounts.Repositories;

/// <summary>Query-side repository for the account projection.</summary>
public interface IAccountReadRepository
{
    /// <summary>Reads a projected account or reports why the read cannot be answered.</summary>
    ValueTask<Result<AccountReadModel>> GetAsync(TenantId tenant, Uuid accountId, CancellationToken ct);
}
