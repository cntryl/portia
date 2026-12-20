using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cntryl.Cassie.Commands;

namespace Cntryl.Portia;

public abstract partial class CassieProjectionStore
{
    async ValueTask<DomainEventPosition?> IProjectionSourceStore.ReadCheckpointSourceAsync(
        ProjectionBatchContext context,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        var identity = GetProjectionKey(context.Identity);
        await using var read = await OpenReadCoreAsync(ct).ConfigureAwait(false);
        await using var command = read.CreateCommand(
            $"SELECT cursor, source_event FROM {_database.CheckpointTable} WHERE identity = @identity");
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "identity", Value = identity });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var found = await reader.ReadAsync(ct).ConfigureAwait(false);
        var checkpoint = found ? DecodeCheckpoint(reader.GetString(0)) : ProjectionCheckpoint.Start;

        if (checkpoint != context.Checkpoint)
            throw new ProjectionConcurrencyException("The Cassie projection checkpoint changed; reload progress.");

        return found ? DecodeSource(reader, 1) : null;
    }

    ValueTask IProjectionSourceStore.StageCheckpointSourceAsync(ProjectionWriteBatch batch, DomainEventPosition source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(source.Stream);
        ct.ThrowIfCancellationRequested();
        var session = batch.GetState<Session>(_writeOwner);
        var pattern = batch.Identity.Pattern;

        if (source.Stream.Realm != pattern.Realm || pattern.Area is { } area && source.Stream.Area != area ||
            pattern.Resource is { } resource && source.Stream.Resource != resource)
        {
            throw new ArgumentException("The source event must belong to the active projection's stream pattern.", nameof(source));
        }

        session.Source = source;
        return ValueTask.CompletedTask;
    }

    internal static ProjectionCheckpoint DecodeCheckpoint(string cursor) =>
        cursor.Length == 0 ? ProjectionCheckpoint.Start : new ProjectionCheckpoint(new EventCursor(cursor));

    static string? EncodeSource(DomainEventPosition? source) => source is null
        ? null : JsonSerializer.Serialize(source, CassieProjectionJsonContext.Default.DomainEventPosition);

    internal static DomainEventPosition? DecodeSource(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;

        try
        {
            return JsonSerializer.Deserialize(reader.GetString(ordinal), CassieProjectionJsonContext.Default.DomainEventPosition)
                is { Stream: not null } source ? source : throw new JsonException("The source event is missing its stream.");
        }
        catch (JsonException error)
        {
            throw new JsonException("Cassie could not decode projection source evidence. Rebuild from retained event history.", error);
        }
    }
}

[JsonSerializable(typeof(DomainEventPosition))]
sealed partial class CassieProjectionJsonContext : JsonSerializerContext;
