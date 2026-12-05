using System.Text.Json.Serialization;

namespace Portia.Accounts.Common.Features.Transactions.Commands;

/// <summary>Deposits money into an existing account.</summary>
/// <param name="Tenant">The tenant that owns the account.</param>
/// <param name="AccountId">The account identity.</param>
/// <param name="AmountCents">The positive deposit amount in cents.</param>
/// <param name="RequestId">The caller's stable identity for this deposit.</param>
[Discriminator("transactions.deposit_funds", 1)]
public sealed record DepositFunds(
    TenantId Tenant,
    Uuid AccountId,
    long AmountCents,
    [property: JsonPropertyName("deposit_id")] Uuid RequestId
) : IRequest, ITransactionRequest;
