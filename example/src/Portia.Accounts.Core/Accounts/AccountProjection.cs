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
public sealed class AccountProjector(IAccountProjectionRepository accounts, IDomainEventReader events)
    : IProjectorHandler<AccountOpened>, IProjectorHandler<FundsDeposited>
{
    /// <inheritdoc />
    public ValueTask<Result> HandleAsync(IProjectorContext<AccountOpened> context, CancellationToken ct) =>
        ApplyAsync(context.Identity, context.Source, ct);

    /// <inheritdoc />
    public ValueTask<Result> HandleAsync(IProjectorContext<FundsDeposited> context, CancellationToken ct) =>
        ApplyAsync(context.Identity, context.Source, ct);

    async ValueTask<Result> ApplyAsync(CheckpointIdentity identity, DomainEventRecord record, CancellationToken ct)
    {
        var (checkpoint, previous) = await accounts.GetProgressAsync(identity, ct).ConfigureAwait(false);
        var verified = previous is null
            ? checkpoint == ProjectionCheckpoint.Start
            : await previous.MatchesAsync(events, ct).ConfigureAwait(false);

        if (!verified)
            return RequestError.Unavailable("The balance projection cannot be verified against its event history. Rebuild it in a new generation.");

        var ev = record.Event;
        var current = await accounts.GetForUpdateAsync(ev.Metadata.AggregateId, ct).ConfigureAwait(false);
        var source = new AccountProjectionSource(record.Stream, record.ResourceOffset, ev.Metadata.EventId);
        await accounts.SaveAsync(AccountProjection.Apply(current, ev), source, ct).ConfigureAwait(false);
        return Result.Success;
    }
}
