using System.Text.Json.Serialization;

namespace Portia.Accounts.Common.Features.Transactions.Commands;

/// <summary>Posts a debit after checking an advisory balance for sufficient funds.</summary>
[Discriminator("transactions.withdraw_funds", 1)]
public sealed record WithdrawFunds(
    TenantId Tenant,
    Uuid AccountId,
    [property: JsonPropertyName("withdrawal_id")] Uuid RequestId,
    long AmountCents
) : IRequest, ITransactionRequest;
