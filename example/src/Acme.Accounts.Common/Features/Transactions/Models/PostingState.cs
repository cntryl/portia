namespace Acme.Accounts.Common.Features.Transactions.Models;

/// <summary>States recorded by the transaction owner.</summary>
public enum PostingState
{
    /// <summary>The terms are committed and the terminal fact has not been confirmed.</summary>
    Pending,
    /// <summary>The transaction records acceptance.</summary>
    Accepted,
    /// <summary>The transaction records refusal.</summary>
    Refused
}
