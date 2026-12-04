namespace Portia.Accounts;

/// <summary>Pure event-to-view reducer for the account read model.</summary>
public static class AccountProjection
{
    /// <summary>Applies one account event to its current projected value.</summary>
    /// <param name="current">The current view, or null before the account is opened.</param>
    /// <param name="ev">The event to fold into the view.</param>
    /// <returns>The updated view.</returns>
    public static AccountReadModel Apply(AccountReadModel? current, DomainEvent ev) => ev switch
    {
        AccountOpened opened when current is null =>
            new AccountReadModel(opened.Metadata.AggregateId, opened.InitialBalanceCents),
        FundsDeposited deposit when current is not null && current.AccountId == deposit.Metadata.AggregateId =>
            current with { BalanceCents = checked(current.BalanceCents + deposit.AmountCents) },
        AccountOpened => throw new InvalidOperationException("An account projection cannot open the same account twice."),
        FundsDeposited => throw new InvalidOperationException("An account must be opened before a deposit is projected."),
        _ => throw new ArgumentException($"Unsupported account event '{ev.GetType().Name}'.", nameof(ev))
    };
}

/// <summary>Projects account events into the ordinary account read repository.</summary>
public sealed class AccountProjector(IAccountProjectionRepository accounts)
    : IProjectorHandler<AccountOpened>, IProjectorHandler<FundsDeposited>
{
    /// <inheritdoc />
    public ValueTask<Result> HandleAsync(IProjectorContext<AccountOpened> context, CancellationToken ct) =>
        ApplyAsync(context.Source, ct);

    /// <inheritdoc />
    public ValueTask<Result> HandleAsync(IProjectorContext<FundsDeposited> context, CancellationToken ct) =>
        ApplyAsync(context.Source, ct);

    async ValueTask<Result> ApplyAsync(DomainEventRecord record, CancellationToken ct)
    {
        var ev = record.Event;
        var (current, history) = await accounts.GetForUpdateAsync(ev.Metadata.AggregateId, ct).ConfigureAwait(false);

        if (current is not null && history is null)
            return RequestError.Unavailable("The balance has no source evidence. Rebuild it in a new generation.");

        var source = DomainEventPosition.FromRecord(record);
        await accounts.SaveAsync(AccountProjection.Apply(current, ev),
            new AccountProjectionHistory(history?.Opening ?? source, source), ct).ConfigureAwait(false);
        return Result.Success;
    }
}
