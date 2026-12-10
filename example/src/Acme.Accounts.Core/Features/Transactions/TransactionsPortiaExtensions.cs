using Acme.Accounts.Core.Features.Transactions.Execution;

namespace Acme.Accounts.Core.Features.Transactions;

/// <summary>Registers the ledger's individual debit and credit commands.</summary>
public static class TransactionsPortiaExtensions
{
    internal sealed class TransactionRequests;

    /// <summary>Adds postings to an application that composes the Accounts feature.</summary>
    public static PortiaBuilder AddTransactionsFeature(this PortiaBuilder builder)
    {
        builder.Services.TryAddScoped<TransactionPosting>();
        return builder.AddRequestGroup<TransactionRequests>();
    }
}
