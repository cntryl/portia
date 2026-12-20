namespace Acme.Accounts.Common.Features.Transactions.Events;

/// <summary>Initializes a ledger period with the balance carried from its predecessor.</summary>
/// <param name="OpeningBalanceCents">The balance before the first decision in this period.</param>
[Discriminator("transactions.balance_period_opened", 1)]
public sealed record BalancePeriodOpened(long OpeningBalanceCents) : DomainEvent;
