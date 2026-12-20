using System.Collections.Generic;
using System.Globalization;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Accounts;

namespace Acme.Accounts.Core.Features.Transactions.Aggregates;

/// <summary>Owns the available balance during one bounded account statement period.</summary>
public sealed class BalancePeriod : Aggregate
{
    /// <summary>Number of distinct posting decisions that close a period.</summary>
    public const int DecisionsPerPeriod = 32;

    readonly Uuid _accountId;
    readonly long _period;
    readonly Dictionary<Uuid, BalanceSettled> _decisions = [];
    long _balance;

    internal BalancePeriod(TenantId tenant, Uuid accountId, long period)
        : base(Uuid.CreateVersion5(accountId, period.ToString(CultureInfo.InvariantCulture)),
            StreamFor(tenant, accountId, period))
    {
        _accountId = accountId;
        _period = period;
        On<BalancePeriodOpened>(opened => _balance = opened.OpeningBalanceCents);
        On<BalanceSettled>(Apply);
    }

    /// <summary>Identifies one bounded period for the given account.</summary>
    public static EventStreamAddress StreamFor(TenantId tenant, Uuid accountId, long period) =>
        new(tenant.Value, AccountsPortiaExtensions.StreamArea,
            $"balance-{accountId}-{period.ToString(CultureInfo.InvariantCulture)}");

    internal Result<Decision> Decide(Uuid transaction, long amount, long openingBalance)
    {
        if (_decisions.TryGetValue(transaction, out var decided))
        {
            return decided.AmountCents == amount
                ? new Decision(decided, _balance)
                : RequestError.Conflict("The ledger already decided different terms for this transaction.");
        }

        if (_decisions.Count == DecisionsPerPeriod)
            return new Decision(null, _balance);

        if (IsNew)
            RaiseEvent(new BalancePeriodOpened(openingBalance));

        var accepted = amount < 0 ? _balance >= -amount : _balance <= long.MaxValue - amount;
        var settled = new BalanceSettled(_accountId, _period, transaction, amount, accepted);
        RaiseEvent(settled);
        return new Decision(settled, _balance);
    }

    void Apply(BalanceSettled settled)
    {
        _decisions.Add(settled.TransactionId, settled);

        if (settled.Accepted)
            _balance = checked(_balance + settled.AmountCents);
    }

    internal readonly record struct Decision(BalanceSettled? Outcome, long Balance);
}
