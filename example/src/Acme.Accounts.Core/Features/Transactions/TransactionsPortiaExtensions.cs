using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Accounts;
using Acme.Accounts.Core.Features.Transactions.Execution;
using Acme.Accounts.Core.Features.Transactions.Handlers;
using Acme.Accounts.Core.Features.Transactions.Reactors;

namespace Acme.Accounts.Core.Features.Transactions;

/// <summary>Registers the ledger's individual debit and credit commands.</summary>
public static class TransactionsPortiaExtensions
{
    /// <summary>Adds postings to an application that composes the Accounts feature.</summary>
    public static PortiaBuilder AddTransactionsFeature(this PortiaBuilder builder)
    {
        builder.Services.TryAddScoped<TransactionPosting>();
        var ledger = EventStreamPattern.ForTenant(AccountsPortiaExtensions.StreamArea);
        return builder.AddEventStreamSource<TransactionPosted>(ledger)
            .AddEventStreamSource<BalanceSettled>(ledger)
            .AddEventStreamSource<TransactionRequested>(ledger)
            .AddReactor<ReconcilePosting>("ReconcilePosting", ledger)
            .AddRequestFeature(static feature => feature
                .AddRequestHandler<DepositFundsHandler>()
                .AddRequestHandler<GetPostingStatusHandler>()
                .AddRequestHandler<WithdrawFundsHandler>());
    }
}
