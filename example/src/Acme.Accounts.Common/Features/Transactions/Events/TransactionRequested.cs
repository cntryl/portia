namespace Acme.Accounts.Common.Features.Transactions.Events;

/// <summary>Freezes the terms of a posting before its outcome is known.</summary>
/// <param name="AccountId">The requested account.</param>
/// <param name="AmountCents">The signed amount.</param>
/// <param name="StartPeriod">The first ledger period the posting will consult.</param>
[Discriminator("transactions.transaction_requested", 1)]
public sealed record TransactionRequested(Uuid AccountId, long AmountCents, long StartPeriod = 0) : DomainEvent;
