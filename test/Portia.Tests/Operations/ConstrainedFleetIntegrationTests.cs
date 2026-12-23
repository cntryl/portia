using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Cntryl.Cassie.Connection;
using static Cntryl.Portia.OperationalDurabilityIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Checks that the qualification distinguishes capacity recovery from a fresh sampler reading.</summary>
public sealed class FleetObservationTests
{
    /// <summary>The host can have free memory before admission has recovered.</summary>
    [Fact]
    public void ShouldWaitForAdmissionGivenOnlyTheMemorySampleRecovered()
    {
        // Arrange
        var sample = new FleetObservation { Started = true, Pressured = false, Target = 1, Maximum = 2 };

        // Act
        var recovered = sample.Recovered;

        // Assert
        Assert.False(recovered);
    }
}

/// <summary>Exercises cold placement and recovery with isolated, limited worker processes.</summary>
[Trait("Category", "FleetQualification")]
public sealed class ConstrainedFleetIntegrationTests
{
    const string WorkerImage = "mcr.microsoft.com/dotnet/aspnet:11.0";
    const string Realm = "qualification";
    const string Checkpoints = "kv://qualification/portia/checkpoints";
    const int ProcessorCount = 240;

    /// <summary>The fleet catches up, keeps its leases under load, and resumes from durable progress after loss.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(9)]
    public async Task ShouldCatchUpAndRecoverGivenConstrainedWorkers(int workerCount)
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;
        var name = "portia-fleet-" + Guid.NewGuid().ToString("N");
        var fitz = name + "-fitz";
        var cassie = name + "-cassie";
        var workerIds = Enumerable.Range(1, workerCount).Select(index => $"worker{index}").ToArray();
        var workers = workerIds.Select(worker => $"{name}-{worker}").ToArray();
        var root = Directory.CreateTempSubdirectory(name).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "signals")).FullName;
        var containers = new List<string>();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var binaries = Path.GetFullPath(
            $"../../../../../test/Portia.Operations.TestWorker/bin/{configuration}/net11.0", AppContext.BaseDirectory);
        var workerFiles = Path.Combine(root, "app");
        // Deliberately track latest: provider regressions must fail this qualification.
        var fitzImage = Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") ?? "ghcr.io/cntryl/fitz:latest";
        var cassieImage = Environment.GetEnvironmentVariable("CASSIE_TEST_IMAGE") ?? "ghcr.io/cntryl/cassie:latest";
        var networkCreated = false;

        try
        {
            foreach (var file in Directory.EnumerateFiles(binaries, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(workerFiles, Path.GetRelativePath(binaries, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }

            await DockerAsync("network", "create", name);
            networkCreated = true;
            await DockerAsync("run", "-d", "--name", fitz, "--network", name, "--network-alias", "fitz",
                "-p", "127.0.0.1::4090", "-e", "OTEL_ENABLED=false",
                "-e", "FITZ_ADMIN_AUTH_MODE=open", "-e", "FITZ_AUTH_REQUIRED=false",
                "-e", "FITZ_STORAGE_MODE=local", "-e", "FITZ_STORAGE_PATH=/tmp/fitz", "-e", "FITZ_TCP_ENABLED=false",
                fitzImage);
            containers.Add(fitz);
            await DockerAsync("run", "-d", "--name", cassie, "--network", name, "--network-alias", "cassie",
                "-p", "127.0.0.1::5432",
                "-e", "CASSIE_STORAGE_MODE=memory", "-e", "CASSIE_ROOT_PASSWORD=portia-cassie-test",
                "-e", "CASSIE_ALLOW_INSECURE_NON_LOOPBACK_LISTEN=1", cassieImage);
            containers.Add(cassie);
            var runtime = await DockerAsync("run", "--rm", WorkerImage, "dotnet", "--list-runtimes");
            TestContext.Current.TestOutputHelper!.WriteLine(runtime);

            foreach (var image in new[] { fitzImage, cassieImage, WorkerImage })
            {
                TestContext.Current.TestOutputHelper!.WriteLine(
                    await DockerAsync("image", "inspect", "--format", "{{json .RepoDigests}}", image));
            }

            var endpoint = new Uri($"ws://{IPEndPoint.Parse((await DockerAsync("port", fitz, "4090/tcp")).Trim())}/ws");
            await using var client = new FitzClient(new ClientConfig(endpoint));
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(30)), ct);
            var checkpoints = new FitzKvCheckpointStore(client.Kv, Checkpoints, KvDurability.Sync);
            var endpointPort = IPEndPoint.Parse((await DockerAsync("port", cassie, "5432/tcp")).Trim());
            await using var database = new CassieDataSource($"Host={endpointPort.Address};Port={endpointPort.Port};" +
                "Database=postgres;Username=root;Password=portia-cassie-test;SSL Mode=Disable");
            using var projections = new CassieProjectionDatabase(database);
            var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(
                new DomainEventTypeCatalog().Register<ValueChanged>(1, "portia.durability.changed")));
            var aggregate = Uuid.CreateVersion4();
            var pattern = EventStreamPattern.ForPattern(Realm, "source");
            var stream = new EventStreamAddress(Realm, "source", aggregate.ToString());
            var first = DomainEventSeed.Attach(new ValueChanged(7), aggregate, 1);
            var second = DomainEventSeed.Attach(new ValueChanged(11), aggregate, 2);
            var expectedEffects = new Dictionary<Uuid, int>();

            for (var index = 0; index < 160; index++)
            {
                var reactor = "reaction" + index.ToString(CultureInfo.InvariantCulture);
                var identity = new ReactionEffectIdentity(reactor, new WorkloadIdentity(reactor));
                expectedEffects.Add(identity.Create(first.Metadata.EventId, "qualification"), first.Value);
                expectedEffects.Add(identity.Create(second.Metadata.EventId, "qualification"), second.Value);
            }

            foreach (var (worker, index) in workers.Select((worker, index) => (worker, index)))
            {
                await DockerAsync("create", "--name", worker, "--network", name, "--cpus", "0.5",
                    "--memory", "512m", "--memory-swap", "512m", "--init",
                    "--mount", $"type=bind,source={workerFiles},target=/app,readonly",
                    "--mount", $"type=bind,source={folder},target=/signals", WorkerImage,
                    "dotnet", "/app/Portia.Operations.TestWorker.dll", "fleet", $"worker{index + 1}");
                containers.Add(worker);
            }

            // Act
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromMinutes(1));
            var elapsed = Stopwatch.StartNew();
            await Task.WhenAll(workers.Select(worker => DockerAsync("start", worker)));
            await UntilAsync(() => ReadAll().All(item => item.Started), startup.Token);
            var startTimes = await Task.WhenAll(workers.Select(async worker =>
                DateTimeOffset.Parse((await DockerAsync("inspect", "--format", "{{.State.StartedAt}}", worker)).Trim(),
                    CultureInfo.InvariantCulture)));
            await events.AppendAsync(stream, 0, [first], ct);
            var cursor = await events.GetTailCursorAsync(pattern, ct);
            var initial = await UntilFleetAsync(state => state.Sum(item => item.Ready) >= ProcessorCount &&
                state.Sum(item => item.Active) == 256 && state.Sum(item => item.IncompleteBootstraps) == 1, startup.Token);
            var initialLeases = await InventoryAsync();
            var cold = elapsed.Elapsed;
            var beforeBootstrap = ReadAll().Sum(item => item.Bootstraps);

            await File.WriteAllTextAsync(Path.Combine(folder, "pressure"), "", ct);
            var reduced = await UntilFleetAsync(state => state.All(item => item.Pressured && item.MemoryLimited), ct);
            var skippedBefore = reduced.Sum(item => item.SkippedSchedules);
            var pressured = await UntilFleetAsync(state => state.Sum(item => item.SkippedSchedules) > skippedBefore &&
                state.All(item => item.Pressured && item.MemoryLimited), ct);
            var beforePause = await InventoryAsync();
            await DockerAsync("pause", workers[0]);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            finally
            {
                await DockerAsync("unpause", workers[0]);
            }

            if (elapsed.Elapsed < TimeSpan.FromMinutes(1))
                await Task.Delay(TimeSpan.FromMinutes(1) - elapsed.Elapsed, ct);

            await File.WriteAllTextAsync(Path.Combine(folder, "dependency"), "", ct);
            File.Delete(Path.Combine(folder, "pressure"));
            var restored = await UntilFleetAsync(state => state.All(item => item.Recovered), ct);
            var baseline = restored.Sum(item => item.CompletedSchedules);
            var warmed = await UntilFleetAsync(state => state.Sum(item => item.Bootstraps) == 1 &&
                state.Sum(item => item.CompletedSchedules) > baseline &&
                state.All(item => item.Recovered && item.IncompleteBootstraps == 0), ct);

            var beforeCpu = await InventoryAsync();
            await File.WriteAllTextAsync(Path.Combine(folder, "cpu"), "", ct);
            await Task.Delay(TimeSpan.FromSeconds(70), ct);
            var afterCpu = await InventoryAsync();
            File.Delete(Path.Combine(folder, "cpu"));
            var remaining = TimeSpan.FromMinutes(6.25) - elapsed.Elapsed;

            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, ct);

            var stable = ReadAll();
            var health = await Task.WhenAll(workers.Select(worker => DockerAsync("inspect", "--format",
                "{{.State.Running}} {{.State.OOMKilled}} {{.RestartCount}}", worker)));
            var previous = await ProgressAsync(ct);
            var beforeLoss = await InventoryAsync();
            var handoffStarted = elapsed.Elapsed;
            await DockerAsync("kill", workers[0]);
            await events.AppendAsync(stream, 1, [second], ct);
            var secondCursor = await events.GetTailCursorAsync(pattern, ct);
            var takenOver = await WaitForTakeoverAsync(secondCursor, ct);
            var afterLoss = await InventoryAsync();
            var moved = beforeLoss.Keys.Where(route =>
                beforeLoss[route].HolderIncarnation != afterLoss[route].HolderIncarnation).ToHashSet(StringComparer.Ordinal);
            var fleet = new FleetRunOptions { MembershipSelector = "lease://qualification/members/*" };
            var displaced = previous.Keys.Where(identity => moved.Contains(
                FitzWorkloadShards.Route(fleet, new WorkloadIdentity(identity.ComponentName)))).ToArray();
            var movedReactor = displaced.First(identity => identity.ComponentName.StartsWith("reaction", StringComparison.Ordinal));
            var projection = displaced.First(identity => identity.ComponentName.StartsWith("model", StringComparison.Ordinal));
            var staleSave = await Record.ExceptionAsync(() => ((IConditionalProjectionCheckpointStore)checkpoints)
                .SaveAsync(movedReactor, previous[movedReactor], previous[movedReactor], ct).AsTask());
            await using var probe = new ProjectionProbe(projections, projection.ComponentName);
            var staleBatch = await Record.ExceptionAsync(async () =>
            {
                await using var batch = await probe.BeginAsync(new ProjectionBatchContext(projection, previous[projection]), ct);
                await batch.CommitAsync(previous[projection], ct);
            });
            var recovered = elapsed.Elapsed - handoffStarted;
            using var restart = CancellationTokenSource.CreateLinkedTokenSource(ct);
            restart.CancelAfter(TimeSpan.FromSeconds(65));
            File.Delete(Path.Combine(folder, workerIds[0]));
            await DockerAsync("start", workers[0]);
            var restarted = await UntilFleetAsync(state => state.All(item => item.Started) &&
                state.Select(item => (item.Active, item.Ready)).SequenceEqual(initial.Select(item => (item.Active, item.Ready))),
                restart.Token);
            var restoredShards = await InventoryAsync();
            var effects = await ReadEventsAsync(events, "effects", ct);
            var bootstraps = await ReadEventsAsync(events, "bootstrap", ct);
            var projected = await ReadModelsAsync(cassie, ct);
            var byWorker = new FleetAssignmentCache();
            var names = workerIds;
            var settings = new FleetRunOptions { MembershipSelector = "lease://qualification/members/*" };
            var lostShards = byWorker.GetAssignments(Enumerable.Range(0, 256)
                .Select(shard => FitzWorkloadShards.Route(settings, shard)).ToArray(), names, names[0]);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"Initial coverage after {cold}, recovery after {recovered}, original placement restored after {elapsed.Elapsed}. " +
                $"Observed {stable.Sum(item => item.SkippedSchedules)} skipped and {stable.Sum(item => item.CompletedSchedules)} completed firings. " +
                $"Pressure sample: {string.Join(", ", pressured.Select(item => item.MemoryInUse))} bytes in use.");
            TestContext.Current.TestOutputHelper.WriteLine(
                $"Lease events by worker: {string.Join(", ", initial.Select((item, index) =>
                    $"{workerIds[index]} grants={item.Grants}, released={item.LeaseReleases}, lost={item.LeaseLosses}"))}");

            // Assert
            Assert.InRange(startTimes.Max() - startTimes.Min(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
            Assert.Equal(256, initial.Sum(item => item.Active));
            Assert.Equal(ProcessorCount, previous.Count);
            Assert.Equal(256, initialLeases.Count);
            Assert.All(initialLeases, lease => Assert.Equal(lease.Value.AcquiredAt, beforeLoss[lease.Key].AcquiredAt));
            Assert.Equal(0, beforeBootstrap);
            Assert.True(pressured.Sum(item => item.SkippedSchedules) > skippedBefore);
            Assert.True(warmed.Sum(item => item.CompletedSchedules) > baseline);
            Assert.Equal(0, stable.Sum(item => item.LostSchedules));
            Assert.Equal(0, stable.Sum(item => item.LeaseLosses));
            Assert.All(pressured, item =>
            {
                Assert.Equal(512L * 1024 * 1024, item.MemoryLimit);
                Assert.Equal(1, item.Target);
                Assert.True(item.Maximum > item.Target);
            });
            Assert.Equal(256, beforePause.Count);
            Assert.True(beforePause.Values.Min(item => item.ExpiresIn) > TimeSpan.FromSeconds(4));
            Assert.Equal(256, afterCpu.Count);
            Assert.All(afterCpu, item =>
            {
                Assert.Equal(beforePause[item.Key].AcquiredAt, item.Value.AcquiredAt);
                Assert.Equal(beforeCpu[item.Key].HolderIncarnation, item.Value.HolderIncarnation);
                Assert.True(item.Value.Renewals > beforeCpu[item.Key].Renewals);
            });
            Assert.Equal(initial.Select(item => item.Active), stable.Select(item => item.Active));
            Assert.Equal(initial.Select(item => item.Active), restarted.Select(item => item.Active));
            Assert.Equal(256, restoredShards.Count);
            Assert.All(restoredShards, item =>
            {
                var original = beforePause[item.Key];
                Assert.Equal(lostShards.Contains(item.Key), item.Value.HolderIncarnation != original.HolderIncarnation);
            });
            Assert.Equal(initial.Sum(item => item.Grants), stable.Sum(item => item.Grants));
            Assert.Equal(ProcessorCount, stable.Sum(item => item.ReadyStarts));
            Assert.All(health, status => Assert.Equal("true false 0", status.Trim()));
            Assert.All(previous.Values, progress => Assert.Equal(cursor, progress.Cursor));
            Assert.True(moved.SetEquals(lostShards));
            Assert.IsType<ProjectionConcurrencyException>(staleSave);
            Assert.IsType<ProjectionConcurrencyException>(staleBatch);
            Assert.Equal(secondCursor, (await checkpoints.LoadAsync(movedReactor, ct)).Cursor);
            Assert.Equal(secondCursor, (await probe.LoadCheckpointAsync(projection, ct)).Cursor);
            Assert.Equal(expectedEffects.Count, effects.Count);
            Assert.All(effects, effect =>
            {
                Assert.True(expectedEffects.Remove(effect.Event.Metadata.EventId, out var expected));
                Assert.Equal(expected, Assert.IsType<ValueChanged>(effect.Event).Value);
            });
            Assert.Empty(expectedEffects);
            Assert.Single(bootstraps);
            Assert.Equal(ProcessorCount, takenOver.Count);
            Assert.All(takenOver.Values, progress => Assert.Equal(secondCursor, progress.Cursor));
            Assert.All(projected, value => Assert.Equal(18, value));

            async Task<Dictionary<string, LeaseListItem>> InventoryAsync() =>
                (await client.Lease.ListAsync("lease://qualification/members-shards/*", limit: 300, ct: ct))
                .Items.ToDictionary(item => item.Route, StringComparer.Ordinal);

            async Task<Dictionary<CheckpointIdentity, ProjectionCheckpoint>> ProgressAsync(CancellationToken token)
            {
                var state = new Dictionary<CheckpointIdentity, ProjectionCheckpoint>();

                for (var index = 0; index < 160; index++)
                {
                    var identity = new CheckpointIdentity("reaction" + index.ToString(CultureInfo.InvariantCulture), pattern);
                    state.Add(identity, await checkpoints.LoadAsync(identity, token));
                }

                for (var index = 0; index < 80; index++)
                {
                    var model = "model" + index.ToString(CultureInfo.InvariantCulture);
                    var identity = CheckpointIdentity.ForVersion(model, pattern, 1);
                    await using var store = new ProjectionProbe(projections, model);
                    state.Add(identity, await store.LoadCheckpointAsync(identity, token));
                }

                return state;
            }

            async Task<Dictionary<CheckpointIdentity, ProjectionCheckpoint>> WaitForTakeoverAsync(
                EventCursor expected,
                CancellationToken token
            )
            {
                using var handoff = CancellationTokenSource.CreateLinkedTokenSource(token);
                handoff.CancelAfter(TimeSpan.FromSeconds(65));

                while (true)
                {
                    var state = await ProgressAsync(handoff.Token);

                    if (ReadAll().Skip(1).Sum(item => item.Active) == 256 && state.Count == ProcessorCount &&
                        state.Values.All(progress => progress.Cursor == expected))
                    {
                        return state;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), handoff.Token);
                }
            }
        }
        catch
        {
            foreach (var container in containers)
                TestContext.Current.TestOutputHelper!.WriteLine(await DockerAsync("logs", "--tail", "50", container));

            throw;
        }
        finally
        {
            try
            {
                if (containers.Count > 0)
                    await DockerAsync(["rm", "-f", "--volumes", .. containers]);
            }
            finally
            {
                try
                {
                    if (networkCreated)
                        await DockerAsync("network", "rm", name);
                }
                finally
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }

        FleetObservation[] ReadAll() => [.. Enumerable.Range(0, workerCount).Select(Read)];

        FleetObservation Read(int index)
        {
            var path = Path.Combine(folder, workerIds[index]);

            if (!File.Exists(path))
                return default;

            return JsonSerializer.Deserialize(File.ReadAllBytes(path), FleetObservationJson.Default.FleetObservation);
        }

        async Task<FleetObservation[]> UntilFleetAsync(Func<FleetObservation[], bool> ready, CancellationToken token)
        {
            FleetObservation[] state = [];
            await UntilAsync(() => ready(state = ReadAll()), token);
            return state;
        }
    }

    static async Task<long[]> ReadModelsAsync(string cassie, CancellationToken ct)
    {
        var binding = IPEndPoint.Parse((await DockerAsync("port", cassie, "5432/tcp")).Trim());
        await using var source = new CassieDataSource(
            $"Host={binding.Address};Port={binding.Port};Database=postgres;Username=root;Password=portia-cassie-test;SSL Mode=Disable");
        await using var connection = await source.OpenConnectionAsync(ct);
        var values = new long[80];

        for (var index = 0; index < values.Length; index++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT value FROM model{index} WHERE id = 1";
            values[index] = (long)(await command.ExecuteScalarAsync(ct))!;
        }

        return values;
    }

    static async Task UntilAsync(Func<bool> ready, CancellationToken ct)
    {
        while (!ready())
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
    }

    static async Task<List<DomainEventRecord>> ReadEventsAsync(FitzEventStore events, string area, CancellationToken ct)
    {
        var result = new List<DomainEventRecord>();

        await foreach (var record in events.ReadAsync(EventStreamPattern.ForPattern(Realm, area), EventCursor.Start, ct))
            result.Add(record);

        return result;
    }

}

sealed class ProjectionProbe(CassieProjectionDatabase database, string name) : CassieProjectionStore(database, name);
