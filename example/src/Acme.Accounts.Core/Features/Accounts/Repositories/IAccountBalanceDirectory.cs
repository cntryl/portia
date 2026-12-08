namespace Acme.Accounts.Core.Features.Accounts.Repositories;

/// <summary>Reads ordered balance pages from the tenant's projection.</summary>
public interface IAccountBalanceDirectory
{
    /// <summary>Reads a page sorted by descending balance and ascending account ID.</summary>
    ValueTask<Result<Page<AccountReadModel>>> ReadPageAsync(
        TenantId tenant,
        PageRequest page,
        DecimalString? minimumBalanceCents,
        CancellationToken ct
    );
}
