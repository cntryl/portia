namespace Portia.Accounts.Common.Features.Transactions.Events;

/// <summary>One committed posting against the account.</summary>
/// <param name="AccountId">The account whose balance the posting changes.</param>
/// <param name="AmountCents">The signed amount. Credits are positive and debits are negative.</param>
[Discriminator("transactions.transaction_posted", 1)]
public sealed record TransactionPosted(Uuid AccountId, long AmountCents) : DomainEvent;
