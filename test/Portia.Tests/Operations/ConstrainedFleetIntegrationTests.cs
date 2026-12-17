using System.Diagnostics;
using System.Globalization;
using System.Net;
using Cntryl.Cassie.Connection;
using static Cntryl.Portia.OperationalDurabilityIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Exercises cold placement and recovery with isolated, limited worker processes.</summary>
[Trait("Category", "FleetQualification")]
public sealed class ConstrainedFleetIntegrationTests
{
    const string WorkerImage = "mcr.microsoft.com/dotnet/aspnet:11.0";
    const string Realm = "qualification";
    const string Operations = "kv://qualification/portia/checkpoints";
    const int ProcessorCount = 240;

    /// <summary>The fleet catches up, keeps its leases under load, and resumes from durable progress after loss.</summary>
    [Fact]
    public async Task ShouldCatchUpAndRecoverGivenThreeConstrainedWorkers()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(12));
        var ct = deadline.Token;
        var name = "portia-fleet-" + Guid.NewGuid().ToString("N");
        var fitz = name + "-fitz";
        var cassie = name + "-cassie";
        var workers = Enumerable.Range(1, 3).Select(index => $"{name}-worker{index}").ToArray();
        var folder = Directory.CreateTempSubdirectory(name).FullName;
        var containers = new List<string>();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var binaries = Path.GetFullPath(
            $"../../../../../test/Portia.Operations.TestWorker/bin/{configuration}/net11.0", AppContext.BaseDirectory);
        var workerFiles = Path.Combine(folder, "app");
        Directory.CreateDirectory(workerFiles);

        foreach (var file in Directory.EnumerateFiles(binaries, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(workerFiles, Path.GetRelativePath(binaries, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        var fitzImage = Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") ?? "ghcr.io/cntryl/fitz:latest";
        var cassieImage = Environment.GetEnvironmentVariable("CASSIE_TEST_IMAGE") ?? "ghcr.io/cntryl/cassie:latest";
        await DockerAsync("network", "create", name);

        try
        {
            await DockerAsync("run", "-d", "--name", fitz, "--network", name, "--network-alias", "fitz",
                "-p", "127.0.0.1::4090", "-e", "FITZ_ADMIN_AUTH_MODE=open", "-e", "FITZ_AUTH_REQUIRED=false",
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
            var journal = new FitzOperationalStore(client.Kv, Operations);
            var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(
                new DomainEventTypeCatalog().Register<ValueChanged>(1, "portia.durability.changed")));
            var aggregate = Uuid.CreateVersion4();
            var pattern = EventStreamPattern.ForPattern(Realm, "source");
            var stream = new EventStreamAddress(Realm, "source", aggregate.ToString());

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
            await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(7), aggregate, 1)], ct);
            var cursor = await events.GetTailCursorAsync(pattern, ct);
            var initial = await UntilFleetAsync(state => state.Sum(item => item.Ready) >= ProcessorCount &&
                state.Sum(item => item.Active) == 256, startup.Token);
            var initialWriters = (await journal.ListAsync(OperationalScope.Global, ct))
                .ToDictionary(item => item.Target, item => item.OwnerSession);
            var cold = elapsed.Elapsed;
            var baseline = initial.Sum(item => item.CompletedSchedules);
            var beforeBootstrap = ReadAll().Sum(item => item.Bootstraps);

            await File.WriteAllTextAsync(Path.Combine(folder, "pressure"), "", ct);
            var pressured = await UntilFleetAsync(state => state.Sum(item => item.SkippedSchedules) > 0 &&
                state.All(item => item.Pressured), ct);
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
            var warmed = await UntilFleetAsync(state => state.Sum(item => item.Bootstraps) == 1 &&
                state.Sum(item => item.CompletedSchedules) > baseline && state.All(item => !item.Pressured), ct);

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
            var previous = (await journal.ListAsync(OperationalScope.Global, ct))
                .ToDictionary(item => item.Target, item => item);
            var handoffStarted = elapsed.Elapsed;
            await DockerAsync("kill", workers[0]);
            await events.AppendAsync(stream, 1, [DomainEventSeed.Attach(new ValueChanged(11), aggregate, 2)], ct);
            var secondCursor = await events.GetTailCursorAsync(pattern, ct);
            var takenOver = await WaitForTakeoverAsync(secondCursor, ct);
            var changed = takenOver.First(item => item.OwnerSession != previous[item.Target].OwnerSession);
            var stale = previous[changed.Target];
            var accepted = await journal.CompareExchangeAsync(stale with { Revision = stale.Revision + 1 },
                stale.Revision, stale.OwnerSession, ct);
            var recovered = elapsed.Elapsed - handoffStarted;
            File.Delete(Path.Combine(folder, "worker1"));
            await DockerAsync("start", workers[0]);
            var restarted = await UntilFleetAsync(state => state.All(item => item.Started) &&
                state.Sum(item => item.Active) == 256 && state.Sum(item => item.Ready) == ProcessorCount &&
                state[0].Ready == initial[0].Ready, ct);
            var effects = await ReadEventsAsync(events, "effects", ct);
            var bootstraps = await ReadEventsAsync(events, "bootstrap", ct);
            var projected = await ReadModelsAsync(cassie, ct);
            var byWorker = new FleetAssignmentCache();
            var names = new[] { "worker1", "worker2", "worker3" };
            var settings = new FleetRunOptions { MembershipSelector = "lease://qualification/members/*" };
            var lostShards = byWorker.GetAssignments(Enumerable.Range(0, 256)
                .Select(shard => FitzWorkloadShards.Route(settings, shard)).ToArray(), names, names[0]);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"Initial coverage after {cold}, recovery after {recovered}, original placement restored after {elapsed.Elapsed}. " +
                $"Observed {stable.Sum(item => item.SkippedSchedules)} skipped and {stable.Sum(item => item.CompletedSchedules)} completed firings. " +
                $"Pressure sample: {string.Join(", ", pressured.Select(item => item.MemoryInUse))} bytes in use.");

            // Assert
            Assert.InRange(startTimes.Max() - startTimes.Min(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
            Assert.Equal(256, initial.Sum(item => item.Grants));
            Assert.Equal(ProcessorCount, initialWriters.Count);
            Assert.Equal(0, beforeBootstrap);
            Assert.True(warmed.Sum(item => item.SkippedSchedules) > 0);
            Assert.True(warmed.Sum(item => item.CompletedSchedules) > baseline);
            Assert.All(pressured, item => Assert.Equal(512L * 1024 * 1024, item.MemoryLimit));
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
            Assert.Equal(256, stable.Sum(item => item.Grants));
            Assert.Equal(ProcessorCount, stable.Sum(item => item.ReadyStarts));
            Assert.All(health, status => Assert.Equal("true false 0", status.Trim()));
            Assert.All(previous, item =>
            {
                Assert.Equal(cursor.Value, item.Value.Checkpoint);
                Assert.Equal(initialWriters[item.Key], item.Value.OwnerSession);
            });
            Assert.False(accepted);
            Assert.Equal(320, effects.Count);
            Assert.Equal(320, effects.Select(effect => effect.Event.Metadata.EventId).Distinct().Count());
            Assert.Single(bootstraps);
            Assert.Equal(ProcessorCount, takenOver.Count);
            Assert.All(takenOver, item =>
            {
                Assert.Equal(secondCursor.Value, item.Checkpoint);
                var ownerMoved = lostShards.Contains(FitzWorkloadShards.Route(settings, new WorkloadIdentity(item.Target.Processor)));
                Assert.Equal(ownerMoved, item.OwnerSession != previous[item.Target].OwnerSession);
            });
            Assert.All(projected, value => Assert.Equal(18, value));

            async Task<Dictionary<string, LeaseListItem>> InventoryAsync() =>
                (await client.Lease.ListAsync("lease://qualification/members-shards/*", limit: 300, ct: ct))
                .Items.ToDictionary(item => item.Route, StringComparer.Ordinal);

            async Task<IReadOnlyList<OperationalProcessorState>> WaitForTakeoverAsync(
                EventCursor expected,
                CancellationToken token
            )
            {
                using var handoff = CancellationTokenSource.CreateLinkedTokenSource(token);
                handoff.CancelAfter(TimeSpan.FromSeconds(65));

                while (true)
                {
                    var state = await journal.ListAsync(OperationalScope.Global, handoff.Token);

                    if (Read(1).Active + Read(2).Active == 256 && state.Count == ProcessorCount &&
                        state.All(item => item.Checkpoint == expected.Value))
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
            if (containers.Count > 0)
                await DockerAsync(["rm", "-f", .. containers]);

            await DockerAsync("network", "rm", name);
            Directory.Delete(folder, recursive: true);
        }

        Observation[] ReadAll() => [Read(0), Read(1), Read(2)];

        Observation Read(int index)
        {
            var path = Path.Combine(folder, $"worker{index + 1}");

            if (!File.Exists(path))
                return default;

            var fields = File.ReadAllLines(path);
            return new Observation(true, int.Parse(fields[0], CultureInfo.InvariantCulture),
                int.Parse(fields[1], CultureInfo.InvariantCulture), int.Parse(fields[2], CultureInfo.InvariantCulture),
                int.Parse(fields[3], CultureInfo.InvariantCulture), int.Parse(fields[4], CultureInfo.InvariantCulture),
                int.Parse(fields[5], CultureInfo.InvariantCulture), int.Parse(fields[6], CultureInfo.InvariantCulture),
                bool.Parse(fields[7]), long.Parse(fields[8], CultureInfo.InvariantCulture),
                long.Parse(fields[9], CultureInfo.InvariantCulture));
        }

        async Task<Observation[]> UntilFleetAsync(Func<Observation[], bool> ready, CancellationToken token)
        {
            Observation[] state = [];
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

    readonly record struct Observation(bool Started, int Grants, int Active, int Ready, int ReadyStarts,
        int Bootstraps, int CompletedSchedules, int SkippedSchedules, bool Pressured, long MemoryLimit, long MemoryInUse);
}
