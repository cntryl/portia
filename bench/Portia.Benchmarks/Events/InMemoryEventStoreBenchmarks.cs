using Cntryl.Portia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Measures the cost of empty reads and repeated processor drains over committed history.</summary>
[MemoryDiagnoser]
public class InMemoryEventStoreBenchmarks
{
    static readonly EventStreamPattern Area = EventStreamPattern.ForPattern("bench", "orders");
    static readonly EventStreamPattern Realm = EventStreamPattern.ForPattern("bench");
    readonly InMemoryEventStore _store = new();
    EventCursor _areaTail;
    EventCursor _realmTail;
    EventStreamAddress _stream = null!;
    DomainEvent[] _events = [];

    /// <summary>Number of committed events in the history.</summary>
    [Params(128, 1024, 4096)]
    public int EventCount { get; set; }

    /// <summary>Builds a history and captures both independent pattern positions.</summary>
    [GlobalSetup]
    public async Task Setup()
    {
        var id = Uuid.CreateVersion4();
        _stream = new EventStreamAddress("bench", "orders", id.ToString());
        _events = Enumerable.Range(1, EventCount)
            .Select(index => DomainEventSeed.Attach(new Change(index), id, (ulong)index))
            .ToArray();
        await _store.AppendAsync(_stream, 0, _events);
        _areaTail = await _store.GetTailCursorAsync(Area);
        _realmTail = await _store.GetTailCursorAsync(Realm);
    }

    /// <summary>Reads an exhausted area after every record has been processed.</summary>
    [Benchmark]
    public ValueTask<int> EmptyAreaRead() => ReadAsync(Area, _areaTail);

    /// <summary>Reads an exhausted realm after every record has been processed.</summary>
    [Benchmark]
    public ValueTask<int> EmptyRealmRead() => ReadAsync(Realm, _realmTail);

    /// <summary>Replays an area in bounded passes, resuming from each page's last cursor.</summary>
    [Benchmark]
    public async Task ReplayInPages()
    {
        var cursor = EventCursor.Start;

        while (cursor != _areaTail)
        {
            var count = 0;

            await foreach (var record in _store.ReadAsync(Area, cursor, default))
            {
                cursor = record.NextCursor;

                if (++count == 32)
                    break;
            }
        }
    }

    async ValueTask<int> ReadAsync(EventStreamPattern pattern, EventCursor cursor)
    {
        var count = 0;

        await foreach (var record in _store.ReadAsync(pattern, cursor, default))
            count++;

        return count;
    }

    /// <summary>Commits one event at a time and drains two registered reactors after each append.</summary>
    [Benchmark]
    public async Task AppendAndDrain()
    {
        await using var application = new ApplicationFixture(builder =>
        {
            builder.AddReactor<AreaReactor>("area", Area);
            builder.AddReactor<RealmReactor>("realm", Realm);
        });
        var store = application.Services.GetRequiredService<IEventStore>();

        for (var index = 0; index < _events.Length; index++)
        {
            await store.AppendAsync(_stream, (ulong)index, [_events[index]]);
            await application.RunUntilIdleAsync([]);
        }
    }

    [Discriminator("benchmark.memory-change")]
    internal sealed record Change(int Value) : DomainEvent;

    internal sealed class AreaReactor : IReactorHandler<Change>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<Change> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class RealmReactor : IReactorHandler<Change>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<Change> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }
}
