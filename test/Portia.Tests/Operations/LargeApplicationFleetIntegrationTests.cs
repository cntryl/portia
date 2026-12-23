using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using Cntryl.Cassie.Connection;
using static Cntryl.Portia.OperationalDurabilityIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Cold-starts an application with thousands of registrations on small workers.</summary>
[Trait("Category", "FleetQualification")]
public sealed class LargeApplicationFleetIntegrationTests
{
    const string WorkerImage = "mcr.microsoft.com/dotnet/aspnet:11.0";
    const int History = 80;
    const int Arrivals = 5;

    /// <summary>
    ///     Workers catch up on existing history and keep advancing without running out of memory. In cloud mode
    ///     each sync commit waits for object storage, as it does in production.
    /// </summary>
    [Theory]
    [InlineData(70, 130, 1, "local")]
    [InlineData(70, 130, 3, "local")]
    [InlineData(290, 510, 1, "local")]
    [InlineData(290, 510, 3, "local")]
    [InlineData(LargeApplication.ProjectionCount, LargeApplication.ReactorCount, 3, "local")]
    [InlineData(LargeApplication.ProjectionCount, LargeApplication.ReactorCount, 3, "cloud")]
    public async Task ShouldCatchUpAndKeepAdvancingGivenLargeApplicationOnConstrainedWorkers(
        int projectionCount,
        int reactorCount,
        int workerCount,
        string storage
    )
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(12));
        var ct = deadline.Token;
        var output = TestContext.Current.TestOutputHelper!;
        var name = "portia-large-" + Guid.NewGuid().ToString("N");
        var (fitz, cassie, objects) = (name + "-fitz", name + "-cassie", name + "-objects");
        var workers = Enumerable.Range(1, workerCount).Select(index => $"{name}-worker{index}").ToArray();
        var binaries = Path.GetFullPath("../../../../../test/Portia.Operations.TestWorker/bin/" +
            $"{new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name}/net11.0", AppContext.BaseDirectory);
        var containers = new List<string>();
        _ = await DockerAsync("network", "create", name);

        try
        {
            string[] store = ["-e", "FITZ_STORAGE_MODE=local", "-e", "FITZ_STORAGE_PATH=/tmp/fitz"];

            if (storage == "cloud")
            {
                containers.Add(objects);
                _ = await DockerAsync("run", "-d", "--name", objects, "--network", name, "--network-alias", "objects",
                    "--memory", "1g", "-e", "SQRZL_BLOBS_PATH=/app/blobs", "-e", "SQRZL_BUCKET_LIST=fitz",
                    "-e", "SQRZL_ACCESS_KEY_ID=portia-test", "-e", "SQRZL_SECRET_ACCESS_KEY=portia-local-secret",
                    Environment.GetEnvironmentVariable("SQRZL_TEST_IMAGE") ?? "ghcr.io/sqrzl/sqrzl:latest");
                store =
                [
                    "-e", "FITZ_STORAGE_MODE=cloud", "-e", "FITZ_STORAGE_PROVIDER=s3-compatible",
                    "-e", "FITZ_STORAGE_ENDPOINT=http://objects:9000", "-e", "FITZ_STORAGE_BUCKET=fitz",
                    "-e", "FITZ_STORAGE_CACHE_PATH=/tmp/fitz", "-e", "AWS_ACCESS_KEY_ID=portia-test",
                    "-e", "AWS_SECRET_ACCESS_KEY=portia-local-secret"
                ];
            }

            containers.Add(fitz);
            _ = await DockerAsync(["run", "-d", "--name", fitz, "--network", name, "--network-alias", "fitz",
                "--restart", "on-failure", "--memory", "1g", "-p", "127.0.0.1::4090", "-e", "OTEL_ENABLED=false",
                "-e", "FITZ_ADMIN_AUTH_MODE=open", "-e", "FITZ_AUTH_REQUIRED=false", "-e", "FITZ_TCP_ENABLED=false",
                .. store, Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") ?? "ghcr.io/cntryl/fitz:latest"]);
            containers.Add(cassie);
            _ = await DockerAsync("run", "-d", "--name", cassie, "--network", name, "--network-alias", "cassie",
                "--memory", "1g", "-p", "127.0.0.1::5432", "-e", "CASSIE_STORAGE_MODE=memory",
                "-e", "CASSIE_ROOT_PASSWORD=portia-cassie-test", "-e", "CASSIE_ALLOW_INSECURE_NON_LOOPBACK_LISTEN=1",
                Environment.GetEnvironmentVariable("CASSIE_TEST_IMAGE") ?? "ghcr.io/cntryl/cassie:latest");
            var broker = IPEndPoint.Parse((await DockerAsync("port", fitz, "4090/tcp")).Trim());
            await using var client = new FitzClient(new ClientConfig(new Uri($"ws://{broker}/ws")));
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(30)), ct);
            var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(
                new DomainEventTypeCatalog().Register<ValueChanged>(1, "portia.durability.changed")));
            var checkpoints = new FitzKvCheckpointStore(client.Kv, "kv://qualification/portia/checkpoints");
            var database = IPEndPoint.Parse((await DockerAsync("port", cassie, "5432/tcp")).Trim());
            await using var models = new CassieDataSource($"Host={database.Address};Port={database.Port};" +
                "Database=postgres;Username=root;Password=portia-cassie-test;SSL Mode=Disable");
            using var progress = new CassieProjectionDatabase(models, readOnly: true);
            var aggregates = Enumerable.Range(0, LargeApplication.AreaCount).Select(_ => Uuid.CreateVersion4()).ToArray();
            await AppendAsync(0, History);

            foreach (var worker in workers)
            {
                containers.Add(worker);
                _ = await DockerAsync("create", "--name", worker, "--network", name, "--cpus", "0.5",
                    "--memory", "512m", "--memory-swap", "512m", "--init",
                    "--mount", $"type=bind,source={binaries},target=/app,readonly", WorkerImage,
                    "dotnet", "/app/Portia.Operations.TestWorker.dll", "large-fleet", worker,
                    projectionCount.ToString(CultureInfo.InvariantCulture), reactorCount.ToString(CultureInfo.InvariantCulture));
            }

            // Act
            var active = workers;
            var elapsed = Stopwatch.StartNew();
            _ = await Task.WhenAll(workers.Select(worker => DockerAsync("start", worker)));
            await UntilCaughtUpAsync(History);
            var cold = elapsed.Elapsed;
            await AppendAsync(History, Arrivals);
            await UntilCaughtUpAsync(History + Arrivals);
            var states = await Task.WhenAll(workers.Select(StateAsync));
            var arrivals = elapsed.Elapsed - cold;
            var peaks = await Task.WhenAll(workers.Select(PeakMemoryAsync));
            var takeover = Stopwatch.StartNew();
            _ = await DockerAsync("stop", workers[0]);

            if (workerCount == 1)
                _ = await DockerAsync("start", workers[0]);
            else
                active = workers[1..];

            await AppendAsync(History + Arrivals, 1);
            await UntilCaughtUpAsync(History + Arrivals + 1);
            takeover.Stop();
            var after = await Task.WhenAll(active.Select(StateAsync));
            var recoveredPeaks = await Task.WhenAll(active.Select(PeakMemoryAsync));
            _ = await Task.WhenAll(active.Select(worker => DockerAsync("stop", worker)));
            output.WriteLine($"Caught up after {cold}, arrivals after {arrivals}, takeover after {takeover.Elapsed}. " +
                $"Peak MiB {string.Join(", ", peaks)}, survivors {string.Join(", ", recoveredPeaks)}.");

            // Assert
            Assert.All(states.Concat(after), state => Assert.Equal("true false 0", state));

            foreach (var worker in workers)
            {
                var traffic = (await DockerAsync("logs", worker)).Split('\n')
                    .Where(line => line.StartsWith("Traffic ", StringComparison.Ordinal)).ToArray();
                Assert.NotEmpty(traffic);
                output.WriteLine(string.Join(Environment.NewLine, traffic));
            }

            async Task AppendAsync(int offset, int count)
            {
                for (var area = 0; area < aggregates.Length; area++)
                {
                    var stream = new EventStreamAddress(LargeApplication.Realm,
                        LargeApplication.Area(area).Area!, aggregates[area].ToString());
                    await events.AppendAsync(stream, (ulong)offset, [.. Enumerable.Range(offset, count).Select(position =>
                        DomainEventSeed.Attach(new ValueChanged(1), aggregates[area], (ulong)position + 1))], ct);
                }
            }

            async Task UntilCaughtUpAsync(int expected)
            {
                var tails = await Task.WhenAll(Enumerable.Range(0, LargeApplication.AreaCount)
                    .Select(area => events.GetTailCursorAsync(LargeApplication.Area(area), ct).AsTask()));
                var reactors = Enumerable.Range(0, reactorCount).ToHashSet();
                var projections = Enumerable.Range(0, projectionCount).ToHashSet();
                await using var connection = await models.OpenConnectionAsync(ct);

                while (reactors.Count + projections.Count > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);

                    foreach (var index in reactors.ToArray())
                    {
                        var identity = new CheckpointIdentity(LargeApplication.ReactorName(index), LargeApplication.Area(index));

                        if ((await checkpoints.LoadAsync(identity, ct)).Cursor == tails[index % LargeApplication.AreaCount])
                            _ = reactors.Remove(index);
                    }

                    foreach (var index in projections.ToArray())
                    {
                        var model = LargeApplication.ModelName(index);
                        await using var probe = new ProjectionProbe(progress, model);

                        if (await ReadModelAsync(connection, model) == expected &&
                            (await probe.LoadCheckpointAsync(LargeApplication.Projection(model), ct)).Cursor ==
                            tails[index % LargeApplication.AreaCount])
                        {
                            _ = projections.Remove(index);
                        }
                    }

                    var running = await Task.WhenAll(active.Select(StateAsync));
                    output.WriteLine($"{expected}: {reactors.Count} reactors and {projections.Count} projections behind; " +
                        $"workers {string.Join(" | ", running)}");
                    Assert.All(running, state => Assert.Equal("true false 0", state));
                }
            }

            async Task<long> ReadModelAsync(CassieConnection connection, string model)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT value FROM {model} WHERE id = 1";

                try
                {
                    return (long)(await command.ExecuteScalarAsync(ct))!;
                }
                catch (DbException)
                {
                    // The projection's table appears once a worker activates it.
                    return -1;
                }
            }
        }
        catch
        {
            foreach (var worker in containers.Where(workers.Contains))
                output.WriteLine(await DockerAsync("logs", "--tail", "15", worker));

            throw;
        }
        finally
        {
            _ = await DockerAsync(["rm", "-f", "--volumes", .. containers]);
            _ = await DockerAsync("network", "rm", name);
        }
    }

    static async Task<string> StateAsync(string worker) => (await DockerAsync("inspect", "--format",
        "{{.State.Running}} {{.State.OOMKilled}} {{.RestartCount}}", worker)).Trim();

    static async Task<long> PeakMemoryAsync(string worker) => long.Parse(
        await DockerAsync("exec", worker, "cat", "/sys/fs/cgroup/memory.peak"), CultureInfo.InvariantCulture) >> 20;
}
