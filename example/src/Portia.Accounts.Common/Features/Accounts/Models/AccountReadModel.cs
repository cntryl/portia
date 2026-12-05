namespace Portia.Accounts.Common.Features.Accounts.Models;

/// <summary>The simple account data contract returned by repository queries.</summary>
/// <param name="AccountId">The account identity.</param>
/// <param name="BalanceCents">The projected balance in cents.</param>
public sealed record AccountReadModel(Uuid AccountId, decimal BalanceCents);
