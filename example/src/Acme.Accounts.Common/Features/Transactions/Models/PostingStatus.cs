namespace Acme.Accounts.Common.Features.Transactions.Models;

/// <summary>The committed status and immutable terms of a posting.</summary>
/// <param name="AmountCents">The signed posting amount.</param>
/// <param name="State">The committed lifecycle state.</param>
public sealed record PostingStatus(long AmountCents, PostingState State);
