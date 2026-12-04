namespace Portia.Accounts;

/// <summary>The account was opened with its initial balance.</summary>
/// <param name="InitialBalanceCents">The opening balance in cents.</param>
[Discriminator("accounts.account-opened")]
public sealed record AccountOpened(long InitialBalanceCents) : DomainEvent;

/// <summary>Funds were deposited into the account.</summary>
/// <param name="AmountCents">The deposited amount in cents.</param>
[Discriminator("accounts.funds-deposited")]
public sealed record FundsDeposited(long AmountCents) : DomainEvent;

/// <summary>An account aggregate that enforces its balance invariants on every command.</summary>
public sealed class Account : Aggregate
{
    readonly Uuid? _depositId;
    FundsDeposited? _acceptedDeposit;
    long _openingBalance;

    /// <summary>Creates an account aggregate for one tenant and stable account identity.</summary>
    /// <param name="tenant">The tenant owning the account; its ID is the realm of the account's stream.</param>
    /// <param name="id">The account identity.</param>
    /// <param name="depositId">The deposit being evaluated, when loading the account for a deposit.</param>
    public Account(TenantId tenant, Uuid id, Uuid? depositId = null)
        : base(id, new EventStreamAddress(tenant.Value, AccountFeature.StreamArea, id.ToString()))
    {
        _depositId = depositId;
        On<AccountOpened>(ev =>
        {
            IsOpen = true;
            _openingBalance = ev.InitialBalanceCents;
            BalanceCents = ev.InitialBalanceCents;
        });
        On<FundsDeposited>(ev =>
        {
            BalanceCents = checked(BalanceCents + ev.AmountCents);

            if (_depositId is not null && ev.Metadata.CausationId == _depositId)
                _acceptedDeposit = ev;
        });
    }

    /// <summary>Gets whether the account has been opened.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Gets the current balance in cents.</summary>
    public long BalanceCents { get; private set; }

    /// <summary>Opens the account with a nonnegative starting balance.</summary>
    /// <param name="initialBalanceCents">The opening balance in cents.</param>
    /// <param name="canWrite">Whether new account operations are admitted.</param>
    /// <returns>The command result.</returns>
    public Result<PortiaCreateOutcome> Open(long initialBalanceCents, bool canWrite = true)
    {
        if (IsOpen)
        {
            return _openingBalance == initialBalanceCents
                ? PortiaCreateOutcome.Repeated()
                : RequestError.Conflict("The account was opened with a different starting balance.");
        }

        if (!canWrite)
            return RequestError.Conflict("Account operations are paused.", isTransient: true);

        if (initialBalanceCents < 0)
        {
            return RequestError.Validation("The opening balance cannot be negative.");
        }

        RaiseEvent(new AccountOpened(initialBalanceCents));
        return PortiaCreateOutcome.Created();
    }

    /// <summary>Deposits a positive amount without overflowing the account balance.</summary>
    /// <param name="amountCents">The amount to deposit in cents.</param>
    /// <param name="actor">The actor whose accepted deposit can be repeated.</param>
    /// <param name="canWrite">Whether new account operations are admitted.</param>
    /// <returns>The command result.</returns>
    public Result Deposit(long amountCents, ActorAttribution actor, bool canWrite = true)
    {
        if (_depositId is null || _depositId == Uuid.Empty)
            throw new InvalidOperationException("Load the account with the deposit ID before deciding a deposit.");

        if (!IsOpen)
        {
            return RequestError.NotFound("The account is not open.");
        }

        if (_acceptedDeposit is { } accepted)
        {
            return accepted.AmountCents == amountCents && accepted.Metadata.Actor == actor
                ? Result.Success
                : RequestError.Conflict("The deposit ID was already used for a different deposit.");
        }

        if (!canWrite)
            return RequestError.Conflict("Account operations are paused.", isTransient: true);

        if (amountCents <= 0)
        {
            return RequestError.Validation("The deposit must be positive.");
        }

        if (amountCents > long.MaxValue - BalanceCents)
        {
            return RequestError.Validation("The deposit exceeds the supported balance.");
        }

        RaiseEvent(new FundsDeposited(amountCents));
        return Result.Success;
    }
}
