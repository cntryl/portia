namespace Portia.Accounts.Core.Features.Accounts.Values;

/// <summary>A balance and the source evidence for the committed facts it represents.</summary>
/// <param name="Balance">The projected balance.</param>
/// <param name="History">The opening and most recent balance-changing event.</param>
public sealed record AccountProjectionEntry(AccountReadModel Balance, AccountProjectionHistory History);
