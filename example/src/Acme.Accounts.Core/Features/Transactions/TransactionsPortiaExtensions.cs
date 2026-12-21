using Acme.Accounts.Core.Features.Accounts;
using Acme.Accounts.Core.Features.Transactions.Authorization;
using Acme.Accounts.Core.Features.Transactions.Execution;
using Acme.Accounts.Core.Features.Transactions.Reactors;

namespace Acme.Accounts.Core.Features.Transactions;

/// <summary>Registers the ledger's individual debit and credit commands.</summary>
public static class TransactionsPortiaExtensions
{
    internal sealed class TransactionRequests;

    /// <summary>Adds postings to an application that composes the Accounts feature.</summary>
    public static PortiaBuilder AddTransactionsFeature(this PortiaBuilder builder)
    {
        builder.Services.TryAddScoped<TransactionPosting>();
        var ledger = EventStreamPattern.ForTenant(AccountsPortiaExtensions.StreamArea);
        return builder.AddRequestGroup<TransactionRequests>()
            .AddRequestAuthorizer<SettlePostingAuthorizer>(AuthorizationStage.Principal)
            .AddReactor<ReconcilePosting>("ReconcilePosting", ledger);
    }
}
