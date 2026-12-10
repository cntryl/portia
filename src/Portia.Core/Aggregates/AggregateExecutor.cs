namespace Cntryl.Portia;

/// <summary>Executes one operation against one hydrated aggregate and carries out its commit-or-discard decision.</summary>
/// <param name="reader">Hydrates the aggregate.</param>
/// <param name="writer">Commits what the operation produced.</param>
/// <param name="timeProvider">The clock for default event occurrence times.</param>
public sealed class AggregateExecutor(IAggregateReader reader, IAggregateWriter writer, TimeProvider? timeProvider = null)
    : IAggregateExecutor
{
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public async ValueTask<Result> ExecuteAsync<TAggregate>(
        TAggregate aggregate,
        Func<TAggregate, AggregateOutcome> operation,
        IExecutionContext context,
        CancellationToken ct = default
    )
        where TAggregate : Aggregate
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
        using var execution = aggregate.BeginExecution(context, _clock);
        var hydrated = await reader.HydrateAsync(aggregate, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var outcome = Invoke(hydrated, operation);
        await ApplyAsync(hydrated, outcome.Disposition, context, ct).ConfigureAwait(false);
        return outcome.Result;
    }

    /// <inheritdoc />
    public async ValueTask<Result<TOut>> ExecuteAsync<TAggregate, TOut>(
        TAggregate aggregate,
        Func<TAggregate, AggregateOutcome<TOut>> operation,
        IExecutionContext context,
        CancellationToken ct = default
    )
        where TAggregate : Aggregate
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
        using var execution = aggregate.BeginExecution(context, _clock);
        var hydrated = await reader.HydrateAsync(aggregate, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var outcome = Invoke(hydrated, operation);
        await ApplyAsync(hydrated, outcome.Disposition, context, ct).ConfigureAwait(false);
        return outcome.Result;
    }

    // An operation that throws decided nothing, so nothing it raised may survive: the records are discarded and
    // the instance refuses further use, exactly as after an explicit Discard.
    static TOutcome Invoke<TAggregate, TOutcome>(TAggregate aggregate, Func<TAggregate, TOutcome> operation)
        where TAggregate : Aggregate
    {
        try
        {
            return operation(aggregate);
        }
        catch
        {
            aggregate.DiscardPending();
            throw;
        }
    }

    ValueTask ApplyAsync<TAggregate>(
        TAggregate aggregate,
        AggregateDisposition disposition,
        IExecutionContext context,
        CancellationToken ct
    )
        where TAggregate : Aggregate
    {
        switch (disposition)
        {
            case AggregateDisposition.Commit:
                return writer.SaveAsync(aggregate, context, ct);
            case AggregateDisposition.Discard:
                aggregate.DiscardPending();
                return ValueTask.CompletedTask;
            default:
                aggregate.DiscardPending();
                throw new InvalidOperationException(
                    $"An operation on aggregate '{typeof(TAggregate).FullName}' returned an uninitialized {nameof(AggregateOutcome)}; return AggregateOutcome.Commit or AggregateOutcome.Discard.");
        }
    }
}
