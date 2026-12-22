// The test project links this file and has global usings the worker lacks.
#pragma warning disable IDE0005
using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Fitz;

namespace Cntryl.Portia;

// The durable contract shared by the filtering workers of both versions and by the test that reads them.
static class FilteringFixture
{
    internal const string Realm = "portia-filtering";
    internal const string Area = "source";
    internal const string Projector = "filtering-projector";
    internal const string EffectName = "selected";
    internal static readonly EventStreamPattern Source = EventStreamPattern.ForPattern(Realm, Area);

    // The expanded handler selection replays under identities of its own.
    internal static string Reactor(bool expanded) => expanded ? "filtering-reactor-expanded" : "filtering-reactor";

    internal static CheckpointIdentity ReactorIdentity(bool expanded) => new(Reactor(expanded), Source);

    internal static CheckpointIdentity ProjectionIdentity(bool expanded) =>
        new(Projector, Source, expanded ? "expanded" : null);

    internal static string ProjectionRoute(string run) => $"kv://qualification/filter-projection/{run}";

    internal static string ReactorRoute(string run) => $"kv://qualification/filter-reaction/{run}";

    internal static string Effects(string run, bool expanded) => $"effects-{run}-{(expanded ? "expanded" : "narrow")}";

    internal static JsonDomainEventSerializer Serializer() => new(
        new DomainEventTypeCatalog()
            .Register<FilteringMatch>(1, "qualification.filter.match")
            .Register<FilteringNote>(1, "qualification.filter.note")
            .Register<FilteringIgnored>(1, "qualification.filter.ignored")
            .Register<FilteringEffect>(1, "qualification.filter.effect"),
        [], FilteringFixtureJson.Default.Options);
}

[Discriminator("qualification.filter.match")]
sealed record FilteringMatch(int Value) : DomainEvent;

[Discriminator("qualification.filter.note")]
sealed record FilteringNote(string Text) : DomainEvent;

[Discriminator("qualification.filter.ignored")]
sealed record FilteringIgnored(int Value) : DomainEvent;

[Discriminator("qualification.filter.effect")]
sealed record FilteringEffect(string SourceId) : DomainEvent;

// What one worker process did before every checkpoint reached the source tail.
sealed record FilteringObservation(
    string Version,
    string[] Projected,
    string[] Reacted,
    int FilteredReads,
    int AllFilteredPages,
    int RejectedFilteredReads
);

interface IFilteringProjection
{
    ValueTask<Result> WriteAsync(DomainEvent ev, CancellationToken ct);
}

sealed class FilteringProjectionStore(IKvClient client, string run)
    : FitzKvProjectionStore(client, FilteringFixture.ProjectionRoute(run), FilteringFixture.Projector, KvDurability.Sync),
        IFilteringProjection
{
    static readonly byte[] HistoryKey = "history"u8.ToArray();

    // Appends rather than upserts, so a reapplied event shows up as a duplicate.
    public async ValueTask<Result> WriteAsync(DomainEvent ev, CancellationToken ct)
    {
        var previous = await ReadBatchValueAsync(HistoryKey, ct);
        var history = previous is { } value ? Encoding.UTF8.GetString(value.Span) : string.Empty;
        await WriteBatchValueAsync(HistoryKey, Encoding.UTF8.GetBytes(history + ev.Metadata.EventId + "\n"), ct);
        return Result.Success;
    }

    internal async ValueTask<(ProjectionCheckpoint Checkpoint, string[] History)> ReadAsync(
        CheckpointIdentity identity,
        CancellationToken ct
    )
    {
        await using var transaction = await BeginReadAsync(identity, ct);
        var checkpoint = await ReadCheckpointAsync(transaction, identity, ct);
        var stored = await transaction.GetAsync(HistoryKey, ct);
        return (checkpoint, stored is KvFound value
            ? Encoding.UTF8.GetString(value.Value.Span).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            : []);
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(FilteringMatch))]
[JsonSerializable(typeof(FilteringNote))]
[JsonSerializable(typeof(FilteringIgnored))]
[JsonSerializable(typeof(FilteringEffect))]
[JsonSerializable(typeof(FilteringObservation))]
sealed partial class FilteringFixtureJson : JsonSerializerContext;
