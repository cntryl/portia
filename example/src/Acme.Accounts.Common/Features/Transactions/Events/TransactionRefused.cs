namespace Acme.Accounts.Common.Features.Transactions.Events;

/// <summary>Confirms that the balance owner refused a pending posting.</summary>
/// <param name="AccountId">The requested account.</param>
/// <param name="AmountCents">The signed amount that was refused.</param>
[Discriminator("transactions.transaction_refused", 1)]
public sealed record TransactionRefused(Uuid AccountId, long AmountCents) : DomainEvent;
