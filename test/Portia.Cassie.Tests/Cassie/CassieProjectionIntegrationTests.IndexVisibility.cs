// Each test binds its concrete native repository to the normal projector dispatch.
#pragma warning disable PORTIA112
using System.Data.Common;
using System.Globalization;
using Cntryl.Cassie.Connection;

namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>Observes a committed projection checkpoint before querying its native read model.</summary>
    /// <param name="path">The SQL control or Cassie native query family.</param>
    [Theory]
    [InlineData("sql")]
    [InlineData("graph")]
    [InlineData("time-series")]
    [InlineData("vector")]
    public async Task ShouldObserveCommittedIndexRowsGivenRollbackCatchUpAndVersionActivation(string path)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var cassie = new CassieTestFixture();
        await using var database = await cassie.CreateDatabaseAsync(static _ => { }, ct: ct);
        await using var writerSource = new CassieDataSource(database.ConnectionString);
        await using var readerSource = new CassieDataSource(database.ConnectionString);
        using var writerDatabase = new CassieProjectionDatabase(writerSource, "index_visibility_checkpoints");
        using var readerDatabase = new CassieProjectionDatabase(readerSource, "index_visibility_checkpoints");
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueIncremented>(1, "test.value.incremented")));
        var stream = new EventStreamAddress("cassie-index-" + Uuid.CreateVersion4(), "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var aggregate = Uuid.CreateVersion4();
        var serving = CheckpointIdentity.ForVersion("ServingIndex", pattern, 1);
        var candidate = CheckpointIdentity.ForVersion("CandidateIndex", pattern, 2);
        await using var servingWriter = new VisibilityIndexRepository(writerDatabase, serving, "serving", path);
        await using var servingReader = new VisibilityIndexRepository(readerDatabase, serving, "serving", path);
        await using var candidateWriter = new VisibilityIndexRepository(writerDatabase, candidate, "candidate", path);
        await using var candidateReader = new VisibilityIndexRepository(readerDatabase, candidate, "candidate", path);
        await InitializeProviderAsync();
        var first = await AppendAsync(1);
        var firstCheckpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(pattern, ct));
        var firstWitness = VisibilityIndexRepository.Witness(1, first, serving);
        await servingWriter.PrepareAsync(events, ct);
        var runner = new ProjectorRunner(events);
        _ = await runner.RunAsync(Bind(servingWriter), ProjectionCheckpoint.Start, ct: ct);
        var initialObservation = await ObserveAsync(servingReader);
        var initial = initialObservation with
        {
            Native = await WaitForNativeAsync(servingReader, firstWitness, initialObservation.Native)
        };
        var second = await AppendAsync(2);
        var secondCheckpoint = new ProjectionCheckpoint(await events.GetTailCursorAsync(pattern, ct));
        var secondWitness = VisibilityIndexRepository.Witness(2, second, serving);
        var candidateWitness = VisibilityIndexRepository.Witness(2, second, candidate);
        var rejected = RequestError.Conflict("Reject the staged visibility probe.");
        IndexVisibilityObservation? staged = null;

        // Act
        var failure = await Record.ExceptionAsync(() => runner.RunAsync(Bind(servingWriter, async () =>
        {
            staged = await ObserveAsync(servingReader);
            return Result.Failure(rejected);
        }), firstCheckpoint, ct: ct).AsTask());
        var rolledBack = await ObserveAsync(servingReader);
        _ = await runner.RunAsync(Bind(servingWriter), firstCheckpoint, ct: ct);
        var afterCatchUp = await ObserveAsync(servingReader);
        var visibleAfterCatchUp = await WaitForNativeAsync(servingReader, secondWitness, afterCatchUp.Native);
        var servingPlan = await servingReader.ExplainAsync(ct);

        await candidateWriter.PrepareAsync(events, ct);
        var partial = await runner.RunAsync(Bind(candidateWriter), ProjectionCheckpoint.Start,
            new ProjectionRunOptions { MaxEventsPerPass = 1 }, ct);
        var candidateReceiptWhileBehind = await candidateReader.ReadReceiptAsync(ct);
        var candidateWhileBehind = await candidateReader.ReadNativeAsync(ct);
        var servingWhileCandidateReplays = await ObserveAsync(servingReader);
        var activated = await runner.RunAsync(Bind(candidateWriter), partial, ct: ct);
        var afterActivation = await ObserveAsync(candidateReader);
        var visibleAfterActivation = await WaitForNativeAsync(candidateReader, candidateWitness, afterActivation.Native);
        var candidatePlan = await candidateReader.ExplainAsync(ct);

        // Assert
        AssertSnapshot(initial, serving, firstCheckpoint, first, firstWitness);
        Assert.True(initialObservation.Native is null || initialObservation.Native == firstWitness);
        Assert.Equal(firstWitness, initial.Native);
        Assert.Same(rejected, Assert.IsType<ProcessorFailureException>(failure).Error);
        Assert.Equal(initial, Assert.IsType<IndexVisibilityObservation>(staged));
        Assert.Equal(initial, rolledBack);
        AssertSnapshot(afterCatchUp, serving, secondCheckpoint, second, secondWitness);
        Assert.True(afterCatchUp.Native is null || afterCatchUp.Native == firstWitness || afterCatchUp.Native == secondWitness);
        Assert.Equal(secondWitness, visibleAfterCatchUp);
        Assert.Equal(firstCheckpoint, partial);
        Assert.Equal(RequestErrorKind.Unavailable, candidateReceiptWhileBehind.Error?.Kind);
        Assert.True(candidateReceiptWhileBehind.Error?.IsTransient);
        Assert.Equal(RequestErrorKind.Unavailable, candidateWhileBehind.Error?.Kind);
        Assert.True(candidateWhileBehind.Error?.IsTransient);
        AssertSnapshot(servingWhileCandidateReplays, serving, secondCheckpoint, second, secondWitness);
        Assert.Equal(secondWitness, servingWhileCandidateReplays.Native);
        Assert.Equal(secondCheckpoint, activated);
        AssertSnapshot(afterActivation, candidate, secondCheckpoint, second, candidateWitness);
        Assert.True(afterActivation.Native is null || afterActivation.Native == VisibilityIndexRepository.Witness(1, first, candidate) ||
            afterActivation.Native == candidateWitness);
        Assert.Equal(candidateWitness, visibleAfterActivation);
        Assert.Equal(servingWhileCandidateReplays, await ObserveAsync(servingReader));
        Assert.True(servingPlan.IsSuccess, servingPlan.Error?.Message);
        Assert.True(candidatePlan.IsSuccess, candidatePlan.Error?.Message);
        var servingPlanText = Assert.IsType<string>(servingPlan.Value);
        var candidatePlanText = Assert.IsType<string>(candidatePlan.Value);
        AssertPlan(servingPlanText);
        AssertPlan(candidatePlanText);
        TestContext.Current.TestOutputHelper!.WriteLine($"Cassie {path} checkpoint-first query saw the expected native row at first observation: "
            + $"initial={initialObservation.Native == firstWitness}, catch-up={afterCatchUp.Native == secondWitness}, "
            + $"activation={afterActivation.Native == candidateWitness}. "
            + $"Serving plan: {DescribePlan(servingPlanText)}. Candidate plan: {DescribePlan(candidatePlanText)}.");

        async ValueTask InitializeProviderAsync()
        {
            if (path != "vector")
                return;

            await using var connection = await writerSource.OpenConnectionAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE EXTENSION IF NOT EXISTS vector";
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        async Task<DomainEventPosition> AppendAsync(int probe)
        {
            var offset = (ulong)(probe - 1);
            await events.AppendAsync(stream, offset,
                [DomainEventSeed.Attach(new ValueIncremented(probe), aggregate, (ulong)probe)], ct);
            return DomainEventPosition.FromRecord((await events.ReadRecordAsync(stream, offset, ct))!);
        }

        async ValueTask<IndexVisibilityObservation> ObserveAsync(VisibilityIndexRepository repository)
        {
            var snapshot = await repository.ReadReceiptAsync(ct);
            var native = await repository.ReadNativeAsync(ct);
            Assert.True(snapshot.IsSuccess, snapshot.Error?.Message);
            Assert.True(native.IsSuccess, native.Error?.Message);
            return new IndexVisibilityObservation(snapshot.Value, native.Value);
        }

        async ValueTask<string?> WaitForNativeAsync(VisibilityIndexRepository repository, string expected, string? firstNative)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            var observed = firstNative;

            try
            {
                while (observed != expected)
                {
                    await Task.Delay(25, wait.Token);
                    var result = await repository.ReadNativeAsync(wait.Token);
                    Assert.True(result.IsSuccess, result.Error?.Message);
                    observed = result.Value;
                }
            }
            catch (OperationCanceledException) when (wait.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new InvalidOperationException($"The {path} query did not catch up to its committed checkpoint. Expected '{expected}', got '{observed}'.");
            }

            return observed;
        }

        static void AssertSnapshot(
            IndexVisibilityObservation observation,
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            DomainEventPosition source,
            string witness
        )
        {
            Assert.Equal(identity, observation.Receipt.Identity);
            Assert.Equal(checkpoint, observation.Receipt.Checkpoint);
            Assert.Equal(source, observation.Receipt.Source);
            Assert.Equal(witness, observation.Receipt.Model?.Witness);
        }

        void AssertPlan(string plan)
        {
            switch (path)
            {
                case "sql":
                    Assert.Contains("receipt", plan, StringComparison.Ordinal);
                    break;
                case "graph":
                    Assert.Contains("edge[link]=indexed(index=out:", plan, StringComparison.Ordinal);
                    Assert.Matches(@"graph_reads=index_entries:[1-9][0-9]*,", plan);
                    break;
                case "time-series":
                    Assert.Contains("time_series_storage=bucket-native-v1", plan, StringComparison.Ordinal);
                    break;
                case "vector":
                    Assert.Contains("vector_ann=eligible vector_ann_index=hnsw", plan, StringComparison.Ordinal);
                    break;
            }
        }

        static string DescribePlan(string plan) => string.Join(" ", plan.Split(' ').Where(part =>
            part.StartsWith("graph_reads=", StringComparison.Ordinal) || part.StartsWith("edge[", StringComparison.Ordinal) ||
            part.StartsWith("time_series_storage=", StringComparison.Ordinal) || part.StartsWith("vector_ann", StringComparison.Ordinal) ||
            part.StartsWith("fallback_reason=", StringComparison.Ordinal)));

        static Projector Bind(VisibilityIndexRepository store, Func<ValueTask<Result>>? stagedCheck = null) =>
            ProjectorDispatch<VisibilityIndexProjector>.Create(new VisibilityIndexProjector(store, stagedCheck), store, store.ProbeIdentity);
    }

    internal sealed record IndexReceipt(int Slot, string Witness);

    sealed record IndexVisibilityObservation(ProjectionSnapshot<IndexReceipt?> Receipt, string? Native);

    internal sealed class VisibilityIndexProjector(VisibilityIndexRepository store, Func<ValueTask<Result>>? stagedCheck)
        : IProjectorHandler<ValueIncremented>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueIncremented> context, CancellationToken ct)
        {
            await store.RecordAsync(context.Trigger.Amount, context.Trigger.Metadata.EventId, ct);
            return stagedCheck is null ? Result.Success : await stagedCheck();
        }
    }

    internal sealed class VisibilityIndexRepository(
        CassieProjectionDatabase database,
        CheckpointIdentity identity,
        string prefix,
        string path
    ) : CassieProjectionStore(database, identity, identity.Version!.Value, Tables(prefix, path),
        (schema, ct) => CreateSchemaAsync(schema, prefix, path, ct))
    {
        readonly CassieDataSource _source = database.DataSource;
        readonly CassieProjectionTable<IndexReceipt, int> _receipt = ReceiptTable(prefix);
        internal CheckpointIdentity ProbeIdentity => VersionedIdentity;

        internal static string Witness(int probe, DomainEventPosition source, CheckpointIdentity identity) =>
            Witness(probe, source.EventId, identity);

        static string Witness(int probe, Uuid id, CheckpointIdentity identity) => $"{probe}:{id}:{identity.Version}";

        internal async ValueTask PrepareAsync(FitzEventStore events, CancellationToken ct)
        {
            await ((IVersionedProjectionStore)this).PrepareVersionAsync(VersionedIdentity, VersionedIdentity.Version!.Value,
                new ProjectionVersionOwner(), events, ct);
            await using var connection = await _source.OpenConnectionAsync(ct);

            if (path == "graph")
            {
                await ExecuteAsync(connection, $"CREATE INDEX {prefix}_source_idx ON {prefix}_edges(source_id)", ct);
                await ExecuteAsync(connection, $"""
                    CREATE PROPERTY GRAPH {prefix}_graph
                    VERTEX TABLES ({prefix}_vertices AS node KEY (id) LABEL node PROPERTIES (id))
                    EDGE TABLES ({prefix}_edges AS link KEY (id) SOURCE KEY (source_id) REFERENCES node (id)
                      DESTINATION KEY (target_id) REFERENCES node (id) LABEL link PROPERTIES (probe, witness))
                    """, ct);
            }
            else if (path == "time-series")
            {
                await ExecuteAsync(connection, $"CREATE INDEX {prefix}_hour_idx ON {prefix}_times USING time_series (observed_at) WITH (bucket_width = '1 hour', partition_by = scope)", ct);
            }
            else if (path == "vector")
            {
                await ExecuteAsync(connection, $"CREATE INDEX {prefix}_vector_idx ON {prefix}_vectors USING hnsw (embedding vector_l2_ops)", ct);
            }
        }

        internal async ValueTask RecordAsync(int probe, Uuid eventId, CancellationToken ct)
        {
            var witness = Witness(probe, eventId, VersionedIdentity);
            await UpsertRowAsync(_receipt, new IndexReceipt(1, witness), ct);
            var id = eventId.ToString();

            switch (path)
            {
                case "graph":
                    var anchor = CurrentProjectionKey + "/anchor";
                    await WriteAsync($"INSERT INTO {prefix}_vertices (id) VALUES (@anchor), (@target) ON CONFLICT (id) DO NOTHING",
                        ct, ("anchor", anchor), ("target", id));
                    await WriteAsync($"INSERT INTO {prefix}_edges (id, probe, witness, source_id, target_id) VALUES (@id, @probe, @witness, @anchor, @target)",
                        ct, ("id", id), ("probe", probe), ("witness", witness), ("anchor", anchor), ("target", id));
                    break;
                case "time-series":
                    await WriteAsync($"INSERT INTO {prefix}_times (id, scope, observed_at, witness) VALUES (@id, @scope, @observed, @witness)",
                        ct, ("id", id), ("scope", CurrentProjectionKey), ("observed", new DateTime(2026, 1, 1).AddMinutes(probe)),
                        ("witness", witness));
                    break;
                case "vector":
                    var embedding = string.Create(CultureInfo.InvariantCulture, $"[{3 - probe},0,0]");
                    await WriteAsync($"INSERT INTO {prefix}_vectors (id, witness, embedding) VALUES (@id, @witness, CAST(@embedding AS vector))",
                        ct, ("id", id), ("witness", witness), ("embedding", embedding));
                    break;
            }
        }

        internal ValueTask<Result<ProjectionSnapshot<IndexReceipt?>>> ReadReceiptAsync(CancellationToken ct) =>
            ReadVersionedSnapshotAsync(_receipt, 1, ct);

        internal ValueTask<Result<string?>> ReadNativeAsync(CancellationToken ct) => ReadQueryAsync("", ct);

        internal ValueTask<Result<string?>> ExplainAsync(CancellationToken ct) => ReadQueryAsync("EXPLAIN ANALYZE ", ct);

        ValueTask<Result<string?>> ReadQueryAsync(string explain, CancellationToken ct) =>
            ReadVersionedAsync(async (read, token) =>
            {
                var query = path switch
                {
                    "graph" => $"""
                        SELECT t.witness FROM GRAPH_TABLE ({prefix}_graph MATCH
                          (a IS node WHERE a.id=@anchor)-[e IS link]->(b IS node)
                          COLUMNS (e.probe AS probe, e.witness AS witness)) AS t ORDER BY t.probe DESC LIMIT 1
                        """,
                    "time-series" => $"""
                        SELECT witness FROM {prefix}_times WHERE scope=@scope
                          AND observed_at >= TIMESTAMP '2026-01-01 00:00:00' AND observed_at < TIMESTAMP '2026-01-01 01:00:00'
                        ORDER BY observed_at DESC LIMIT 1
                        """,
                    "vector" => $"SELECT witness, embedding <-> '[0,0,0]'::vector AS distance FROM {prefix}_vectors ORDER BY distance LIMIT 1",
                    _ => $"SELECT witness FROM {prefix}_receipt WHERE portia_scope=@scope AND slot=1"
                };
                await using var command = read.CreateCommand(explain + query);

                if (path == "graph")
                    Bind(command, "anchor", GetProjectionKey(VersionedIdentity) + "/anchor");
                else if (path != "vector")
                    Bind(command, "scope", GetProjectionKey(VersionedIdentity));

                return (string?)await command.ExecuteScalarAsync(token);
            }, ct);

        async ValueTask WriteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
        {
            await using var command = CreateCommand(sql);

            foreach (var (name, value) in parameters)
                Bind(command, name, value);

            _ = await command.ExecuteNonQueryAsync(ct);
        }

        static string[] Tables(string prefix, string path) => path switch
        {
            "graph" => [$"{prefix}_receipt", $"{prefix}_vertices", $"{prefix}_edges"],
            "time-series" => [$"{prefix}_receipt", $"{prefix}_times"],
            "vector" => [$"{prefix}_receipt", $"{prefix}_vectors"],
            _ => [$"{prefix}_receipt"]
        };

        static CassieProjectionTable<IndexReceipt, int> ReceiptTable(string prefix)
        {
            var slot = CassieProjectionColumn<IndexReceipt, int>.Create("slot", CassieProjectionColumnType.Signed32,
                static row => row.Slot, static key => key);
            var witness = CassieProjectionColumn<IndexReceipt, int>.Create("witness", CassieProjectionColumnType.Text,
                static row => row.Witness);
            return new CassieProjectionTable<IndexReceipt, int>($"{prefix}_receipt", [slot, witness], bindings =>
            {
                var readSlot = bindings.Read(slot);
                var readWitness = bindings.Read(witness);
                return row => new IndexReceipt(readSlot(row), readWitness(row));
            });
        }

        static async ValueTask CreateSchemaAsync(CassieProjectionSchema schema, string prefix, string path, CancellationToken ct)
        {
            await ReceiptTable(prefix).CreateSchemaAsync(schema, ct);
            string[] tables = path switch
            {
                "graph" => [$"CREATE TABLE {prefix}_vertices (id TEXT PRIMARY KEY)",
                    $"CREATE TABLE {prefix}_edges (id TEXT PRIMARY KEY, probe INTEGER NOT NULL, witness TEXT NOT NULL, source_id TEXT NOT NULL, target_id TEXT NOT NULL)"],
                "time-series" => [$"CREATE TABLE {prefix}_times (id TEXT PRIMARY KEY, scope TEXT NOT NULL, observed_at TIMESTAMP NOT NULL, witness TEXT NOT NULL)"],
                "vector" => [$"CREATE TABLE {prefix}_vectors (id TEXT PRIMARY KEY, witness TEXT NOT NULL, embedding VECTOR(3) NOT NULL)"],
                _ => []
            };

            foreach (var table in tables)
            {
                await using var command = schema.CreateCommand(table);
                _ = await command.ExecuteNonQueryAsync(ct);
            }
        }

        static async ValueTask ExecuteAsync(CassieConnection connection, string sql, CancellationToken ct)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        static void Bind(DbCommand command, string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            _ = command.Parameters.Add(parameter);
        }
    }
}
