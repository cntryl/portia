using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using Cntryl.Cassie.Connection;
using static Cntryl.Portia.OperationalDurabilityIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Cold-starts an application with thousands of registrations on small journaled workers.</summary>
[Trait("Category", "FleetQualification")]
public sealed class LargeApplicationFleetIntegrationTests
{
    const string WorkerImage = "mcr.microsoft.com/dotnet/aspnet:11.0";
    const int History = 80;
    const int Arrivals = 5;

    /// <summary>Workers catch up on existing history and keep advancing without running out of memory.</summary>
    [Theory]
    [InlineData(LargeApplication.ProjectionCount, LargeApplication.ReactorCount, 3)]
    public async Task ShouldCatchUpAndKeepAdvancingGivenLargeApplicationOnConstrainedWorkers(
        int projectionCount,
        int reactorCount,
        int workerCount
    )
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(12));
        var ct = deadline.Token;
        var output = TestContext.Current.TestOutputHelper!;
        var name = "portia-large-" + Guid.NewGuid().ToString("N");
        var (fitz, cassie) = (name + "-fitz", name + "-cassie");
        var workers = Enumerable.Range(1, workerCount).Select(index => $"{name}-worker{index}").ToArray();
        var binaries = Path.GetFullPath("../../../../../test/Portia.Operations.TestWorker/bin/" +
            $"{new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name}/net11.0", AppContext.BaseDirectory);
        var containers = new List<string>();
        _ = await DockerAsync("network", "create", name);

        try
        {
            containers.Add(fitz);
            _ = await DockerAsync("run", "-d", "--name", fitz, "--network", name, "--network-alias", "fitz",
                "--memory", "1g", "-p", "127.0.0.1::4090", "-e", "OTEL_ENABLED=false", "-e", "FITZ_ADMIN_AUTH_MODE=open",
                "-e", "FITZ_AUTH_REQUIRED=false", "-e", "FITZ_STORAGE_MODE=local", "-e", "FITZ_STORAGE_PATH=/tmp/fitz",
                "-e", "FITZ_TCP_ENABLED=false",
                Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") ?? "ghcr.io/cntryl/fitz:latest");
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
            var journal = new FitzOperationalStore(client.Kv, "kv://qualification/portia/checkpoints");
            var database = IPEndPoint.Parse((await DockerAsync("port", cassie, "5432/tcp")).Trim());
            await using var models = new CassieDataSource($"Host={database.Address};Port={database.Port};" +
                "Database=postgres;Username=root;Password=portia-cassie-test;SSL Mode=Disable");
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
            var elapsed = Stopwatch.StartNew();
            _ = await Task.WhenAll(workers.Select(worker => DockerAsync("start", worker)));
            await UntilCaughtUpAsync(History);
            var cold = elapsed.Elapsed;
            await AppendAsync(History, Arrivals);
            await UntilCaughtUpAsync(History + Arrivals);
            var states = await Task.WhenAll(workers.Select(StateAsync));
            output.WriteLine($"Caught up after {cold}, arrivals after {elapsed.Elapsed - cold}. " +
                $"Peak MiB {string.Join(", ", await Task.WhenAll(workers.Select(PeakMemoryAsync)))}.");

            // Assert
            Assert.All(states, state => Assert.Equal("true false 0", state));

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

                        if ((await journal.LoadAsync(identity, ct)).Cursor == tails[index % LargeApplication.AreaCount])
                            _ = reactors.Remove(index);
                    }

                    foreach (var index in projections.ToArray())
                    {
                        if (await ReadModelAsync(connection, LargeApplication.ModelName(index)) == expected)
                            _ = projections.Remove(index);
                    }

                    var running = await Task.WhenAll(workers.Select(StateAsync));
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
        "{{.State.Running}} {{.State.OOMKilled}} {{.State.ExitCode}}", worker)).Trim();

    static async Task<long> PeakMemoryAsync(string worker) => long.Parse(
        await DockerAsync("exec", worker, "cat", "/sys/fs/cgroup/memory.peak"), CultureInfo.InvariantCulture) >> 20;
}
