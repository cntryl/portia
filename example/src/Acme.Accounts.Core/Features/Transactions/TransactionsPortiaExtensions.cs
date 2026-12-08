using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Transactions.Execution;
using Acme.Accounts.Core.Features.Transactions.Handlers;

namespace Acme.Accounts.Core.Features.Transactions;

/// <summary>Registers the ledger's individual debit and credit commands.</summary>
public static class TransactionsPortiaExtensions
{
    /// <summary>Adds postings to an application that composes the Accounts feature.</summary>
    public static PortiaBuilder AddTransactionsFeature(this PortiaBuilder builder)
    {
        builder.Services.TryAddScoped<TransactionPosting>();
        return builder.AddEvent<TransactionPosted>()
            .AddRequestHandler<DepositFundsHandler>()
            .AddRequestHandler<WithdrawFundsHandler>();
    }
}
