using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Diagnostics;
using Cntryl.Portia;

var connectionString = Required("CASSIE_TEST_CONNECTION_STRING");
if (Environment.GetEnvironmentVariable("CASSIE_QUAL_MODE") == "noop")
{
    await TraceNoopAsync(connectionString);
    return;
}

var storage = Required("CASSIE_QUAL_STORAGE");
var image = Required("CASSIE_QUAL_IMAGE");
var label = Required("CASSIE_QUAL_RUN");
var policyName = Required("CASSIE_QUAL_POLICY");
var checkpointShape = Required("CASSIE_QUAL_CHECKPOINT");
var samples = ReadPositive("CASSIE_QUAL_SAMPLES", 100);
var warmups = ReadPositive("CASSIE_QUAL_WARMUPS", 20);
var instrumentText = Environment.GetEnvironmentVariable("CASSIE_QUAL_INSTRUMENT") ?? "no";

if (instrumentText is not ("yes" or "no"))
    throw new ArgumentException("CASSIE_QUAL_INSTRUMENT must be yes or no.");

var instrument = instrumentText == "yes";
var policy = policyName switch
{
    "default" => CassieProjectionWritePolicy.CassieDefault,
    "strict" => CassieProjectionWritePolicy.Strict,
    "replayable" => CassieProjectionWritePolicy.Replayable,
    _ => throw new ArgumentException("CASSIE_QUAL_POLICY must be default, strict, or replayable.")
};

if (checkpointShape is not ("first" or "existing"))
    throw new ArgumentException("CASSIE_QUAL_CHECKPOINT must be first or existing.");

var prefix = "portia_qual_" + Guid.NewGuid().ToString("N");
var dataTable = prefix + "_data";
var checkpointTable = prefix + "_checkpoints";
var identities = Enumerable.Range(0, checked(samples + warmups)).Select(index =>
    new CheckpointIdentity("qualification", EventStreamPattern.ForPattern("qualification", "projection",
        index.ToString(CultureInfo.InvariantCulture)))).ToArray();
await using var source = new CassieDataSource(connectionString);
using var persistence = new CassieProjectionDatabase(source, checkpointTable, policy);
await using var repository = new QualificationRepository(persistence, dataTable);
await persistence.InitializeAsync();
await using var admin = await source.OpenConnectionAsync();
await using var setup = admin.CreateCommand();
setup.CommandText = $"CREATE TABLE {dataTable} (identity TEXT PRIMARY KEY, value BIGINT NOT NULL)";
_ = await setup.ExecuteNonQueryAsync();

try
{
    foreach (var identity in identities)
    {
        setup.CommandText = $"INSERT INTO {dataTable} (identity, value) VALUES (@identity, 0)";
        setup.Parameters.Clear();
        _ = setup.Parameters.Add(new CassieParameter { ParameterName = "identity", Value = repository.Key(identity) });
        _ = await setup.ExecuteNonQueryAsync();
    }

    var checkpoint = ProjectionCheckpoint.Start;

    if (checkpointShape == "existing")
    {
        await using var initial = await repository.BeginAsync(new ProjectionBatchContext(identities[0], checkpoint));
        await repository.WriteAsync(0);
        checkpoint = new ProjectionCheckpoint(new EventCursor("0"));
        await initial.CommitAsync(checkpoint);
    }

    var observations = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
    var recording = 0;
    using var listener = new ActivityListener
    {
        ShouldListenTo = activitySource => activitySource.Name == CassieDiagnostics.Name,
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        ActivityStopped = activity =>
        {
            if (Volatile.Read(ref recording) == 1)
            {
                var name = activity.GetTagItem("db.operation.name") as string ?? activity.DisplayName;
                observations.AddOrUpdate(name, 1, static (_, count) => count + 1);
            }
        }
    };

    if (instrument)
        ActivitySource.AddActivityListener(listener);

    var durations = new List<double>(samples);
    var started = DateTimeOffset.UtcNow;

    for (var index = 0; index < identities.Length; index++)
    {
        var identity = checkpointShape == "first" ? identities[index] : identities[0];
        var previous = checkpointShape == "first" ? ProjectionCheckpoint.Start : checkpoint;
        var next = new ProjectionCheckpoint(new EventCursor((index + 1).ToString(CultureInfo.InvariantCulture)));
        Volatile.Write(ref recording, instrument && index >= warmups ? 1 : 0);
        var before = Stopwatch.GetTimestamp();
        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, previous)))
        {
            await repository.WriteAsync(index + 1);
            await batch.CommitAsync(next);
        }

        var elapsed = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
        Volatile.Write(ref recording, 0);

        if (index >= warmups)
            durations.Add(elapsed);

        checkpoint = next;
    }

    var finalIdentity = checkpointShape == "first" ? identities[^1] : identities[0];
    var observedCheckpoint = await repository.LoadCheckpointAsync(finalIdentity);
    setup.CommandText = $"SELECT value FROM {dataTable} WHERE identity = @identity";
    setup.Parameters.Clear();
    _ = setup.Parameters.Add(new CassieParameter { ParameterName = "identity", Value = repository.Key(finalIdentity) });
    var value = Convert.ToInt64(await setup.ExecuteScalarAsync(), CultureInfo.InvariantCulture);

    if (observedCheckpoint != checkpoint || value != identities.Length)
        throw new InvalidOperationException("The final projection row or checkpoint did not match the completed workload.");

    for (var index = 0; index < identities.Length; index++)
    {
        var identity = identities[index];
        var used = checkpointShape == "first" || index == 0;
        var expectedValue = checkpointShape == "first" ? index + 1 : used ? identities.Length : 0;
        var expectedCheckpoint = used
            ? new ProjectionCheckpoint(new EventCursor(expectedValue.ToString(CultureInfo.InvariantCulture)))
            : ProjectionCheckpoint.Start;
        var actualCheckpoint = await repository.LoadCheckpointAsync(identity);
        setup.CommandText = $"SELECT value FROM {dataTable} WHERE identity = @identity";
        setup.Parameters.Clear();
        _ = setup.Parameters.Add(new CassieParameter { ParameterName = "identity", Value = repository.Key(identity) });
        var actualValue = Convert.ToInt64(await setup.ExecuteScalarAsync(), CultureInfo.InvariantCulture);

        if (actualCheckpoint != expectedCheckpoint || actualValue != expectedValue)
            throw new InvalidOperationException($"Projection row or checkpoint verification failed for seed {index}.");
    }

    var ordered = durations.Order().ToArray();
    var result = new
    {
        label,
        storage,
        image,
        policy = policyName,
        checkpoint = checkpointShape,
        startedUtc = started,
        completedUtc = DateTimeOffset.UtcNow,
        clientOs = RuntimeInformation.OSDescription,
        clientArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
        runtime = RuntimeInformation.FrameworkDescription,
        warmups,
        samples,
        seedRows = identities.Length,
        batchSize = 1,
        instrumented = instrument,
        elapsedMilliseconds = durations,
        medianMilliseconds = (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2,
        p95Milliseconds = Percentile(ordered, 0.95),
        p99Milliseconds = Percentile(ordered, 0.99),
        observedClientActivities = instrument
            ? observations.OrderBy(entry => entry.Key).ToDictionary(entry => entry.Key, entry => entry.Value)
            : null,
        commitAndSyncCounters = (object?)null,
        verifiedCheckpoint = observedCheckpoint.Cursor.Value,
        verifiedValue = value,
        verifiedRows = identities.Length
    };
    Console.WriteLine(JsonSerializer.Serialize(result));
}
finally
{
    setup.Parameters.Clear();
    setup.CommandText = $"DROP TABLE {dataTable}";
    _ = await setup.ExecuteNonQueryAsync();
    setup.CommandText = $"DROP TABLE {checkpointTable}";
    _ = await setup.ExecuteNonQueryAsync();
}

static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
    ? value : throw new InvalidOperationException($"Set {name}.");

static int ReadPositive(string name, int fallback)
{
    var text = Environment.GetEnvironmentVariable(name);
    return text is null ? fallback : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
        ? value : throw new ArgumentException($"{name} must be a positive integer.");
}

static double Percentile(double[] sorted, double quantile) => sorted[(int)Math.Ceiling(sorted.Length * quantile) - 1];

static async Task TraceNoopAsync(string connectionString)
{
    var table = "portia_qual_noop_" + Guid.NewGuid().ToString("N");
    await using var source = new CassieDataSource(connectionString);
    await using var connection = await source.OpenConnectionAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = $"CREATE TABLE {table} (identity TEXT PRIMARY KEY, cursor TEXT NOT NULL, revision BIGINT NOT NULL)";
    _ = await command.ExecuteNonQueryAsync();

    try
    {
        command.CommandText = $"INSERT INTO {table} (identity, cursor, revision) VALUES (@identity, '', 0)";
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "identity", Value = "probe" });
        _ = await command.ExecuteNonQueryAsync();
        await Task.Delay(TimeSpan.FromSeconds(2));
        var noopStart = DateTimeOffset.UtcNow;
        var noopAffected = 0;

        for (var index = 0; index < 50; index++)
        {
            command.CommandText = $"INSERT INTO {table} (identity, cursor, revision) VALUES (@identity, '', 0) ON CONFLICT (identity) DO NOTHING";
            noopAffected += await command.ExecuteNonQueryAsync();
        }

        var noopEnd = DateTimeOffset.UtcNow;
        await Task.Delay(TimeSpan.FromSeconds(2));
        var writesStart = DateTimeOffset.UtcNow;
        var writesAffected = 0;

        for (var index = 0; index < 50; index++)
        {
            command.CommandText = $"INSERT INTO {table} (identity, cursor, revision) VALUES (@identity, '', 0)";
            command.Parameters.Clear();
            _ = command.Parameters.Add(new CassieParameter { ParameterName = "identity", Value = "control-" + index.ToString(CultureInfo.InvariantCulture) });
            writesAffected += await command.ExecuteNonQueryAsync();
        }

        var writesEnd = DateTimeOffset.UtcNow;
        await Task.Delay(TimeSpan.FromSeconds(2));

        if (noopAffected != 0 || writesAffected != 50)
            throw new InvalidOperationException("No-op and real-write controls did not affect the expected rows.");

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            noopStart,
            noopEnd,
            noopStatements = 50,
            noopAffected,
            writesStart,
            writesEnd,
            writeStatements = 50,
            writesAffected
        }));
    }
    finally
    {
        command.Parameters.Clear();
        command.CommandText = $"DROP TABLE {table}";
        _ = await command.ExecuteNonQueryAsync();
    }
}

sealed class QualificationRepository(CassieProjectionDatabase database, string table)
    : CassieProjectionRepository(database, "qualification")
{
    public string Key(CheckpointIdentity identity) => GetProjectionKey(identity);

    public async ValueTask WriteAsync(long value)
    {
        await using var command = CreateCommand($"UPDATE {table} SET value = @value WHERE identity = @identity");
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "identity", Value = CurrentProjectionKey });
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "value", Value = value });
        _ = await command.ExecuteNonQueryAsync();
    }
}
