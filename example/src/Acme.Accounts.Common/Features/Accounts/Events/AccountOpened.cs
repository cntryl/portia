using System.Text.Json.Serialization;

namespace Acme.Accounts.Common.Features.Accounts.Events;

/// <summary>The account was opened and its owner established.</summary>
/// <param name="Owner">The authenticated identity that owns the account.</param>
[Discriminator("accounts.account_opened", 1)]
public sealed record AccountOpened(ActorAttribution Owner) : DomainEvent
{
    /// <summary>Gets whether postings were settled through balance periods from opening.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UsesBalancePeriods { get; init; }
}
