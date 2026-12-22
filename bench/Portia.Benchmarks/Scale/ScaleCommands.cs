using System.Collections.Concurrent;
using System.Diagnostics;

namespace Cntryl.Portia;

[Discriminator("benchmark.scale_fact_settled", 1)]
sealed record ScaleFactSettled(int Slot, Guid Probe) : DomainEvent;

[Discriminator("benchmark.scale_settle_fact", 1)]
sealed record ScaleSettleFact(string Tenant, int Slot, Guid Probe, Uuid RequestId) : IRequest, IIdentifiedRequest;

// Invariant: one reactor settles one source fact at most once. The reactor's effect identity, which is
// stable for that pair, owns the aggregate, so the stream is complete after its first event.
sealed class ScaleSettlement : Aggregate
{
    internal const string Area = "settlements";
    (int Slot, Guid Probe)? _settled;

    internal ScaleSettlement(string tenant, Uuid id)
        : base(id, new EventStreamAddress(tenant, Area, id.ToString())) =>
        On<ScaleFactSettled>(settled => _settled = (settled.Slot, settled.Probe));

    internal AggregateOutcome Settle(int slot, Guid probe)
    {
        if (_settled is { } prior)
        {
            return AggregateOutcome.Discard(prior == (slot, probe)
                ? Result.Success
                : RequestError.Conflict("The settlement identity already owns another source fact."));
        }

        RaiseEvent(new ScaleFactSettled(slot, probe));
        return AggregateOutcome.Commit(Result.Success);
    }
}

sealed class ScaleSettleFactHandler(IAggregateExecutor aggregates) : IRequestHandler<ScaleSettleFact>
{
    public ValueTask<Result> HandleAsync(IRequestContext<ScaleSettleFact> context, CancellationToken ct)
    {
        var request = context.Request;
        return aggregates.ExecuteAsync(new ScaleSettlement(request.Tenant, request.RequestId),
            settlement => settlement.Settle(request.Slot, request.Probe), context, ct);
    }
}

sealed record ScaleCommandLatency(int Count, double P50, double P95, double P99);

/// <summary>Times each command from dispatch until its handler's result returns to the reactor.</summary>
sealed class ScaleCommandTimings
{
    readonly ConcurrentQueue<double> _milliseconds = new();

    internal void Record(long started) => _milliseconds.Enqueue(Stopwatch.GetElapsedTime(started).TotalMilliseconds);

    internal ScaleCommandLatency Summarize()
    {
        var values = _milliseconds.ToArray();
        Array.Sort(values);
        return new ScaleCommandLatency(values.Length, At(0.50), At(0.95), At(0.99));

        double At(double percentile) => values.Length == 0
            ? 0
            : Math.Round(values[(int)Math.Ceiling(percentile * values.Length) - 1], 1);
    }
}

// The dispatch generator accepts only closed component types, so this installs the dispatch it emits for
// an ordinary single-event handler, as the direct-effect scale reactor does for its batch handler.
sealed class ScaleCommandReactor<TSlot>(
    IRequestBus bus,
    ScaleCommandTimings timings,
    ScaleObservations observations,
    ScaleCounters counters
) : IReactor
    where TSlot : IScaleSlot
{
    internal static void RegisterDispatch() => ReactorDispatch<ScaleCommandReactor<TSlot>>.RegisterGenerated(
        static async (reactor, contexts, ct) =>
        {
            foreach (var context in contexts)
            {
                ct.ThrowIfCancellationRequested();

                if (context.Source.Event is not ScaleBenchmarkEvent trigger)
                    continue;

                var result = await reactor.SettleAsync(context, trigger.Probe, ct);

                if (!result.IsSuccess)
                    return result;
            }

            return Result.Success;
        }, false, (typeof(ScaleBenchmarkEvent), "ScaleBenchmarkEvent [single]"));

    async ValueTask<Result> SettleAsync(IReactorContext context, Guid probe, CancellationToken ct)
    {
        var command = new ScaleSettleFact(context.Source.Stream.Realm, TSlot.Index, probe,
            context.CreateEffectId("settle-fact"));
        var started = Stopwatch.GetTimestamp();
        var result = await bus.SendAsync(command, context, ct);

        if (!result.IsSuccess)
            return result;

        timings.Record(started);
        counters.HandledOne();
        observations.Handled(probe);
        return result;
    }
}
