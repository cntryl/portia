using Cntryl.Portia;
using Cntryl.Portia.Testing;
using Microsoft.Extensions.DependencyInjection;

// A runnable example that is also compiled against freshly packed packages by CI.
// It drains a backlog larger than one pass budget (4096 source records) through the public
// scenarios, which resume from committed progress until the source is caught up.
static class ManualBoundedPassExample
{
    public static async Task RunAsync()
    {
        var id = Uuid.CreateVersion4();
        var events = Enumerable.Range(1, 4097).Select(value => (DomainEvent)new Observed(value)).ToArray();

        var projected = new Seen();
        await new ProjectorScenario().Given(id, events).RunAsync<CountingProjector>(builder =>
        {
            builder.Services.AddSingleton(projected);
            builder.AddProjectionStore<ICountingProjection, CountingProjection>("counting")
                .AddProjector<CountingProjector>("counting", CountingProjector.Source);
        });
        Require(projected.Last == 4097, "Projector scenario must resume past its source-record budget.");

        var reacted = new Seen();
        await new ReactorScenario().Given(id, events).RunAsync<CountingReactor>(builder =>
        {
            builder.Services.AddSingleton(reacted);
            builder.AddReactor<CountingReactor>("counting", CountingReactor.Source);
        });
        Require(reacted.Last == 4097, "Reactor scenario must resume past its source-record budget.");

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await RequireCanceledAsync(() => new ProjectorScenario().Given(id, events).RunAsync<CountingProjector>(builder =>
        {
            builder.Services.AddSingleton(new Seen());
            builder.AddProjectionStore<ICountingProjection, CountingProjection>("counting")
                .AddProjector<CountingProjector>("counting", CountingProjector.Source);
        }, cancellation.Token));
        await RequireCanceledAsync(() => new ReactorScenario().Given(id, events).RunAsync<CountingReactor>(builder =>
        {
            builder.Services.AddSingleton(new Seen());
            builder.AddReactor<CountingReactor>("counting", CountingReactor.Source);
        }, cancellation.Token));
        Require(projected.Last == 4097 && reacted.Last == 4097, "Canceled runs must not execute more handlers.");
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    static async Task RequireCanceledAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
            return;
        }

        throw new InvalidOperationException("Canceled scenario run did not propagate cancellation.");
    }

    [Discriminator("manual-bounded-observed", 1)]
    internal sealed record Observed(int Value) : DomainEvent;

    internal sealed class Seen
    {
        public int Last { get; set; }
    }

    internal interface ICountingProjection;

    internal sealed class CountingProjection : InMemoryProjectionStore, ICountingProjection;

    internal sealed class CountingProjector(ICountingProjection projection, Seen seen) : IBatchProjectorHandler<Observed>
    {
        public ICountingProjection Projection { get; } = projection;

        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("manual", "events");

        public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<Observed>> contexts, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            seen.Last = contexts[^1].Trigger.Value;
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class CountingReactor(Seen seen) : IBatchReactorHandler<Observed>
    {
        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("manual", "events");

        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<Observed>> contexts, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            seen.Last = contexts[^1].Trigger.Value;
            return ValueTask.FromResult(Result.Success);
        }
    }
}
