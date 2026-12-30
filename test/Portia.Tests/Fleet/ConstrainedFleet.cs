using System.Globalization;
using System.Net;
using System.Text.Json;
using Cntryl.Cassie.Connection;
using static Cntryl.Portia.DurabilityIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Isolated Fitz and Cassie containers with worker containers limited to 0.5 CPU and 512 MiB each.</summary>
sealed class ConstrainedFleet : IAsyncDisposable
{
    internal const string Realm = "qualification";
    internal const int ProcessorCount = ReactorCount + ProjectorCount;
    internal const int ReactorCount = 160;
    const int ProjectorCount = 80;
    const int ShardCount = 256;
    const string WorkerImage = "mcr.microsoft.com/dotnet/aspnet:latest";

    static readonly FleetRunOptions Settings = new() { MembershipSelector = "lease://qualification/members/*" };

    readonly string _name = "portia-fleet-" + Guid.NewGuid().ToString("N");
    readonly List<string> _containers = [];
    readonly string _root;
    readonly string _signals;
    CassieDataSource? _database;
    FitzClient? _client;
    bool _networkCreated;

    ConstrainedFleet(int workerCount)
    {
        WorkerIds = [.. Enumerable.Range(1, workerCount).Select(index => $"worker{index}")];
        Workers = [.. WorkerIds.Select(worker => $"{_name}-{worker}")];
        _root = Directory.CreateTempSubdirectory(_name).FullName;
        _signals = Directory.CreateDirectory(Path.Combine(_root, "signals")).FullName;
    }

    internal static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern(Realm, "source");

    /// <summary>The stable fleet identities, in the order of <see cref="Workers" />.</summary>
    internal string[] WorkerIds { get; }

    /// <summary>The worker container names. They are created but not started.</summary>
    internal string[] Workers { get; }

    internal FitzClient Client => _client!;

    internal FitzEventStore Events { get; private set; } = null!;

    internal FitzKvCheckpointStore Checkpoints { get; private set; } = null!;

    internal CassieProjectionDatabase Projections { get; private set; } = null!;

    /// <summary>Starts the providers and creates the workers.</summary>
    internal static async Task<ConstrainedFleet> CreateAsync(int workerCount, CancellationToken ct, string cpuQuota = "0.5")
    {
        var fleet = new ConstrainedFleet(workerCount);

        try
        {
            await fleet.InitializeAsync(cpuQuota, ct);
            return fleet;
        }
        catch
        {
            await fleet.WriteLogsAsync();
            await fleet.DisposeAsync();
            throw;
        }
    }

    /// <summary>The exact shard leases a worker owns when the given workers are the whole fleet.</summary>
    internal static HashSet<string> ShardsOf(string workerId, string[] fleet) => [.. new FleetAssignmentCache().GetAssignments(
        [.. Enumerable.Range(0, ShardCount).Select(shard => FitzWorkloadShards.Route(Settings, shard))], fleet, workerId)];

    /// <summary>The shard lease that covers one processor.</summary>
    internal static string ShardOf(string processor) => FitzWorkloadShards.Route(Settings, new WorkloadIdentity(processor));

    internal static string Reactor(int index) => "reaction" + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>The effect every reactor owes for the given events, by stable effect ID.</summary>
    internal static Dictionary<Uuid, int> ExpectedEffects(params ValueChanged[] events) => Enumerable.Range(0, ReactorCount)
        .Select(index => new ReactionEffectIdentity(Reactor(index), new WorkloadIdentity(Reactor(index))))
        .SelectMany(identity => events.Select(ev => (Id: identity.Create(ev.Metadata.EventId, "qualification"), ev.Value)))
        .ToDictionary(effect => effect.Id, effect => effect.Value);

    /// <summary>Sets a signal that every worker watches.</summary>
    internal Task SignalAsync(string signal, CancellationToken ct) =>
        File.WriteAllTextAsync(Path.Combine(_signals, signal), "", ct);

    /// <summary>Removes a signal, or the last observation of a worker.</summary>
    internal void Clear(string signal) => File.Delete(Path.Combine(_signals, signal));

    internal bool HasSignal(string signal) => File.Exists(Path.Combine(_signals, signal));

    internal FleetObservation[] ReadAll() => [.. WorkerIds.Select(worker =>
    {
        var path = Path.Combine(_signals, worker);
        return File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), FleetObservationJson.Default.FleetObservation)
            : default;
    })];

    internal async Task<FleetObservation[]> UntilAsync(Func<FleetObservation[], bool> ready, CancellationToken ct)
    {
        while (true)
        {
            var state = ReadAll();

            if (ready(state))
                return state;

            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    /// <summary>The broker's own record of who holds each shard.</summary>
    internal async Task<Dictionary<string, LeaseListItem>> InventoryAsync(CancellationToken ct) =>
        (await Client.Lease.ListAsync("lease://qualification/members-shards/*", limit: 300, ct: ct))
        .Items.ToDictionary(item => item.Route, StringComparer.Ordinal);

    /// <summary>The durable checkpoint of every processor.</summary>
    internal async Task<Dictionary<CheckpointIdentity, ProjectionCheckpoint>> ProgressAsync(CancellationToken ct)
    {
        var state = new Dictionary<CheckpointIdentity, ProjectionCheckpoint>();

        for (var index = 0; index < ReactorCount; index++)
        {
            var identity = new CheckpointIdentity(Reactor(index), Source);
            state.Add(identity, await Checkpoints.LoadAsync(identity, ct));
        }

        for (var index = 0; index < ProjectorCount; index++)
        {
            var model = "model" + index.ToString(CultureInfo.InvariantCulture);
            var identity = CheckpointIdentity.ForVersion(model, Source, 1);
            await using var store = new ProjectionProbe(Projections, model);
            state.Add(identity, await store.LoadCheckpointAsync(identity, ct));
        }

        return state;
    }

    /// <summary>Waits until every processor has saved the given position.</summary>
    internal async Task<Dictionary<CheckpointIdentity, ProjectionCheckpoint>> UntilProgressAsync(
        EventCursor expected,
        CancellationToken ct
    )
    {
        while (true)
        {
            var state = await ProgressAsync(ct);

            if (state.Values.All(progress => progress.Cursor == expected))
                return state;

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    /// <summary>The value each projection holds.</summary>
    internal async Task<long[]> ReadModelsAsync(CancellationToken ct)
    {
        await using var connection = await _database!.OpenConnectionAsync(ct);
        var values = new long[ProjectorCount];

        for (var index = 0; index < values.Length; index++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT value FROM model{index} WHERE id = 1";
            values[index] = (long)(await command.ExecuteScalarAsync(ct))!;
        }

        return values;
    }

    internal async Task<List<DomainEventRecord>> ReadEventsAsync(string area, CancellationToken ct)
    {
        var result = new List<DomainEventRecord>();

        await foreach (var record in Events.ReadAsync(EventStreamPattern.ForPattern(Realm, area), EventCursor.Start, ct))
            result.Add(record);

        return result;
    }

    internal async Task WriteLogsAsync()
    {
        foreach (var container in _containers)
            TestContext.Current.TestOutputHelper!.WriteLine(await DockerAsync("logs", "--tail", "50", container));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            Projections?.Dispose();

            if (_database is not null)
                await _database.DisposeAsync();

            if (_client is not null)
                await _client.DisposeAsync();
        }
        finally
        {
            try
            {
                if (_containers.Count > 0)
                    await DockerAsync(["rm", "-f", "--volumes", .. _containers]);
            }
            finally
            {
                try
                {
                    if (_networkCreated)
                        await DockerAsync("network", "rm", _name);
                }
                finally
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
        }
    }

    async Task InitializeAsync(string cpuQuota, CancellationToken ct)
    {
        var (fitz, cassie) = (_name + "-fitz", _name + "-cassie");
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var binaries = Path.GetFullPath(
            $"../../../../../test/Portia.TestWorker/bin/{configuration}/net11.0", AppContext.BaseDirectory);
        var workerFiles = Path.Combine(_root, "app");
        // Deliberately track latest: provider regressions must fail this qualification.
        var fitzImage = Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") ?? "ghcr.io/cntryl/fitz:latest";
        var cassieImage = Environment.GetEnvironmentVariable("CASSIE_TEST_IMAGE") ?? "ghcr.io/cntryl/cassie:latest";

        foreach (var file in Directory.EnumerateFiles(binaries, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(workerFiles, Path.GetRelativePath(binaries, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        await DockerAsync("network", "create", _name);
        _networkCreated = true;
        await DockerAsync("run", "-d", "--name", fitz, "--network", _name, "--network-alias", "fitz",
            "-p", "127.0.0.1::4090", "-e", "OTEL_ENABLED=false",
            "-e", "FITZ_ADMIN_AUTH_MODE=open", "-e", "FITZ_AUTH_REQUIRED=false",
            "-e", "FITZ_STORAGE_MODE=local", "-e", "FITZ_STORAGE_PATH=/tmp/fitz", "-e", "FITZ_TCP_ENABLED=false",
            fitzImage);
        _containers.Add(fitz);
        await DockerAsync("run", "-d", "--name", cassie, "--network", _name, "--network-alias", "cassie",
            "-p", "127.0.0.1::5432",
            "-e", "CASSIE_STORAGE_MODE=memory", "-e", "CASSIE_ROOT_PASSWORD=portia-cassie-test",
            "-e", "CASSIE_ALLOW_INSECURE_NON_LOOPBACK_LISTEN=1", cassieImage);
        _containers.Add(cassie);
        var output = TestContext.Current.TestOutputHelper!;
        output.WriteLine(await DockerAsync("run", "--rm", WorkerImage, "dotnet", "--list-runtimes"));

        foreach (var image in new[] { fitzImage, cassieImage, WorkerImage })
            output.WriteLine(await DockerAsync("image", "inspect", "--format", "{{json .RepoDigests}}", image));

        var broker = IPEndPoint.Parse((await DockerAsync("port", fitz, "4090/tcp")).Trim());
        _client = new FitzClient(new ClientConfig(new Uri($"ws://{broker}/ws")));
        await _client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(30)), ct);
        Checkpoints = new FitzKvCheckpointStore(_client.Kv, "kv://qualification/portia/checkpoints");
        Events = new FitzEventStore(_client.Stream, TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<ValueChanged>(1, "portia.durability.changed")));
        var database = IPEndPoint.Parse((await DockerAsync("port", cassie, "5432/tcp")).Trim());
        _database = new CassieDataSource($"Host={database.Address};Port={database.Port};" +
            "Database=postgres;Username=root;Password=portia-cassie-test;SSL Mode=Disable");
        Projections = new CassieProjectionDatabase(_database);

        foreach (var (worker, id) in Workers.Zip(WorkerIds))
        {
            await DockerAsync("create", "--name", worker, "--network", _name, "--cpus", cpuQuota,
                "--memory", "512m", "--memory-swap", "512m", "--init",
                "--mount", $"type=bind,source={workerFiles},target=/app,readonly",
                "--mount", $"type=bind,source={_signals},target=/signals", WorkerImage,
                "dotnet", "/app/Portia.TestWorker.dll", "fleet", id);
            _containers.Add(worker);
        }
    }
}

sealed class ProjectionProbe(CassieProjectionDatabase database, string name) : CassieProjectionStore(database, name);
