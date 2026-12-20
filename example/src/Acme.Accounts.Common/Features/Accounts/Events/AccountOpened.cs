namespace Acme.Accounts.Common.Features.Accounts.Events;

/// <summary>The account was opened and its owner established.</summary>
/// <param name="Owner">The authenticated identity that owns the account.</param>
/// <param name="UsesBalancePeriods">Whether postings were settled through balance periods from opening.</param>
[Discriminator("accounts.account_opened", 1)]
public sealed record AccountOpened(ActorAttribution Owner, bool UsesBalancePeriods = false) : DomainEvent;
