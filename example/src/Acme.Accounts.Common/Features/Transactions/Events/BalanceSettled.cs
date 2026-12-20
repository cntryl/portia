namespace Acme.Accounts.Common.Features.Transactions.Events;

/// <summary>The authoritative decision for one posting in a ledger period.</summary>
/// <param name="AccountId">The owner of the balance.</param>
/// <param name="Period">The statement period that decided the posting.</param>
/// <param name="TransactionId">The stable posting identity.</param>
/// <param name="AmountCents">The signed amount.</param>
/// <param name="Accepted">Whether the posting changed the available balance.</param>
[Discriminator("transactions.balance_settled", 1)]
public sealed record BalanceSettled(Uuid AccountId, long Period, Uuid TransactionId, long AmountCents, bool Accepted)
    : DomainEvent;
