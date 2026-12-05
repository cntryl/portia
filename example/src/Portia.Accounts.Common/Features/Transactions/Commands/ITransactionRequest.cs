using Portia.Accounts.Common.Features.Accounts.Commands;

namespace Portia.Accounts.Common.Features.Transactions.Commands;

/// <summary>Identifies one posting to an established account.</summary>
public interface ITransactionRequest : IAccountRequest, IIdentifiedRequest
{
    /// <summary>Gets the positive posting amount in cents.</summary>
    long AmountCents { get; }
}
