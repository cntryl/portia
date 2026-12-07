using System.Threading.Channels;

namespace Cntryl.Portia.Consumer;

public sealed class RetryingDepositReactor(RetryingDepositReactor.Attempts attempts, IConsumerScope scope)
    : IReactorHandler<Deposited>
{
    public async ValueTask<Result> HandleAsync(IReactorContext<Deposited> context, CancellationToken ct)
    {
        var attempt = Interlocked.Increment(ref attempts.Count);
        await attempts.Observed.Writer.WriteAsync(new Invocation(context, scope.Id), ct);

        if (attempt == 1)
            return RequestError.Conflict("effect still pending", isTransient: true);

        await attempts.Complete.Task.WaitAsync(ct);
        return Result.Success;
    }

    public sealed class Attempts
    {
        internal int Count;
        public Channel<Invocation> Observed { get; } = Channel.CreateUnbounded<Invocation>();
        public TaskCompletionSource Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed record Invocation(IReactorContext<Deposited> Context, Guid ScopeId);
}

public sealed class DepositOnlyReactor(IConsumerEffects effects, IConsumerScope scope) : IReactorHandler<Deposited>
{
    public const string WorkloadName = "deposit-only";

    public ValueTask<Result> HandleAsync(IReactorContext<Deposited> context, CancellationToken ct)
    {
        effects.Record(WorkloadName, context.Trigger.Metadata.AggregateId, context.Trigger.Amount, scope.Id);
        return ValueTask.FromResult(Result.Success);
    }
}
