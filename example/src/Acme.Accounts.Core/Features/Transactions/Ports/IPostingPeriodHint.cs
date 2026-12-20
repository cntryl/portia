namespace Acme.Accounts.Core.Features.Transactions.Ports;

/// <summary>Supplies an advisory ledger period from an application read model.</summary>
public interface IPostingPeriodHint
{
    /// <summary>Reads a candidate period, if the read model has one for the account.</summary>
    ValueTask<long?> ReadAsync(TenantId tenant, Uuid accountId, CancellationToken ct);
}
