using System.Text.Json.Serialization;

namespace Acme.Accounts.Common.Features.Transactions.Events;

/// <summary>Freezes the terms of a posting before its outcome is known.</summary>
/// <param name="AccountId">The requested account.</param>
/// <param name="AmountCents">The signed amount.</param>
[Discriminator("transactions.transaction_requested", 1)]
public sealed record TransactionRequested(Uuid AccountId, long AmountCents) : DomainEvent
{
    /// <summary>Gets the first ledger period the posting will consult.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long StartPeriod { get; init; }
}
