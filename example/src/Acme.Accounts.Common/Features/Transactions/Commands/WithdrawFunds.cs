using System.Text.Json.Serialization;

namespace Acme.Accounts.Common.Features.Transactions.Commands;

/// <summary>Requests a debit whose outcome is decided by the account ledger.</summary>
[Discriminator("transactions.withdraw_funds", 1)]
public sealed record WithdrawFunds(
    TenantId Tenant,
    Uuid AccountId,
    [property: JsonPropertyName("withdrawal_id")] Uuid RequestId,
    long AmountCents
) : IRequest, ITransactionRequest;
