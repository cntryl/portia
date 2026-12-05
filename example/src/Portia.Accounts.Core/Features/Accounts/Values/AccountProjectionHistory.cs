namespace Portia.Accounts.Core.Features.Accounts.Values;

/// <summary>Identifies the ends of the append-only history represented by an account balance.</summary>
/// <param name="Opening">The source record that opened this account.</param>
/// <param name="Latest">The latest source record that changed the balance.</param>
public sealed record AccountProjectionHistory(DomainEventPosition Opening, DomainEventPosition Latest);
