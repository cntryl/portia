using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Cntryl.Fitz;
using Cntryl.Portia.Testing;

namespace Cntryl.Portia;

/// <summary>
///     Measures Portia's promoted per-tenant processor pattern on a real broker: one worker process hosting
///     every projector and reactor of an application for each tenant. Each phase is written as one JSON line
///     the moment it completes, so a run stopped at its time limit keeps everything it measured.
/// </summary>
/// <remarks>
///     <c>Portia.Benchmarks.dll pattern-scale [options]</c>. Without <c>--endpoint</c> it starts the dedicated
///     broker from <c>bench/fitz-performance.compose.yaml</c>. See <see cref="PatternScaleOptions" />.
/// </remarks>
static class PatternScaleBenchmark
{
    internal static async Task<int> RunAsync(string[] args)
    {
        var options = PatternScaleOptions.Parse(args);
        using var stop = new CancellationTokenSource(options.Limit);
        ConsoleCancelEventHandler onCancel = (_, cancel) =>
        {
            cancel.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += onCancel;

        // A hung shutdown must not outlive the time limit: the artifact is already flushed line by line.
        using var watchdog = new Timer(_ =>
        {
            Console.Error.WriteLine("pattern-scale: exceeded its time limit and did not stop; exiting.");
            Environment.Exit(2);
        }, null, options.Limit + TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);

        var broker = options.Endpoint is null ? await ScaleBroker.EnsureAsync(stop.Token) : null;
        var endpoint = options.Endpoint ?? broker!.Endpoint;
        var artifact = Path.Combine(options.Artifacts,
            $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-t{options.Tenants}-w{options.Workers ?? 1}.jsonl");
        Directory.CreateDirectory(options.Artifacts);
        await using var log = new PhaseLog(artifact);

        try
        {
            var meter = new FitzRequestMeter();
            var config = new ClientConfig(endpoint)
            {
                Timeout = TimeSpan.FromSeconds(30),
                Observability = new FitzObservabilityOptions(null!, null!, meter, meter.Lifecycle)
            };

            if (options.ClientQueue is { } queue)
                config = config with { MaxRequestQueueSize = queue };

            if (options.ClientInFlight is { } inFlight)
                config = config with { MaxInFlightRequests = inFlight };

            await log.WriteAsync("run", new
            {
                options = options.Describe(),
                broker = broker?.Image,
                runtime = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription,
                processorCount = Environment.ProcessorCount,
                client = new { maxRequestQueueSize = config.ResolvedMaxRequestQueueSize, config.MaxInFlightRequests }
            });

            await using var fitz = new FitzClient(config);
            // A recreated local broker may be waiting for the previous storage writer's lease.
            // Give provisioning the startup budget before launching the cold worker processes.
            var connectBudget = broker is null ? TimeSpan.FromSeconds(15) : options.Startup;
            await fitz.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(connectBudget), stop.Token);

            if (options.Workers is not null)
            {
                await PatternScaleFleet.RunAsync(options, endpoint, broker, log, stop.Token);
            }
            else if (options.Quota is { } quota)
            {
                // A second connection shows whether the quota is per session or shared by the domain.
                await using var second = new FitzClient(new ClientConfig(endpoint) { Timeout = TimeSpan.FromSeconds(30) });
                await second.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), stop.Token);
                await using var held = await SubscriptionQuotaProbe.HoldAsync(fitz, quota, stop.Token);
                await log.WriteAsync("quota.first", held.Result);
                await log.WriteAsync("quota.second", await SubscriptionQuotaProbe.MeasureAsync(second, quota, stop.Token));
            }
            else
            {
                await MeasureAsync(fitz, meter, options, broker?.Container,
                    (options.Metrics ?? broker?.Metrics) is { } metrics ? new BrokerMetrics(metrics) : null, log, stop.Token);
            }

            await log.WriteAsync("complete", new { });
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            await log.WriteAsync("stopped", new { reason = "time limit or interrupt", limitSeconds = options.Limit.TotalSeconds });
            return 1;
        }
        catch (Exception ex)
        {
            await log.WriteAsync("failed", new { error = ex.ToString() });
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            Console.Error.WriteLine($"artifact={artifact}");
        }
    }

    static async Task MeasureAsync(
        FitzClient client,
        FitzRequestMeter meter,
        PatternScaleOptions options,
        string? container,
        BrokerMetrics? broker,
        PhaseLog log,
        CancellationToken ct
    )
    {
        var empty = new Dictionary<string, (string Type, double Value)>(StringComparer.Ordinal);
        var shape = new ScaleShape($"scale-{Guid.NewGuid():N}"[..20], options.Projectors, options.Reactors,
            options.Areas, options.Tenants);
        var observations = new ScaleObservations();
        var counters = new ScaleCounters();
        var exceptions = new ExceptionCountingLoggerProvider();
        using var meters = new PortiaMeters();
        await using var host = new ScaleHost(client, shape, observations, counters, exceptions);
        var durability = new PatternScaleDurability(client, shape, host.Events);
        var process = Process.GetCurrentProcess();
        await log.WriteAsync("row", new { shape.Tenants, shape.Projectors, shape.Reactors, shape.Areas, shape.Workloads });

        // Startup: progress every 5 s until every workload is active, or the bound.
        var startupBroker = broker is null ? empty : await broker.ScrapeAsync(ct);
        var started = Stopwatch.GetTimestamp();
        await host.StartAsync(ct);
        var reported = Stopwatch.GetTimestamp();

        while (meters.ActiveWorkloads < shape.Workloads && Stopwatch.GetElapsedTime(started) < options.Startup)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);

            if (Stopwatch.GetElapsedTime(reported) < TimeSpan.FromSeconds(5))
                continue;

            reported = Stopwatch.GetTimestamp();
            await log.WriteAsync("startup.progress", new
            {
                seconds = Seconds(started),
                active = meters.ActiveWorkloads,
                expected = shape.Workloads,
                faults = meters.Faults,
                exceptions = exceptions.Top(5)
            });
        }

        await log.WriteAsync("startup", new
        {
            reachedAllActive = meters.ActiveWorkloads >= shape.Workloads,
            active = meters.ActiveWorkloads,
            expected = shape.Workloads,
            seconds = Seconds(started),
            faults = meters.Faults,
            exceptions = exceptions.Top(10),
            broker = broker is null ? null
                : BrokerMetrics.Delta(startupBroker, await broker.ScrapeAsync(ct), Stopwatch.GetElapsedTime(started).TotalSeconds)
        });

        if (meters.ActiveWorkloads != shape.Workloads)
            throw new TimeoutException("The worker did not start every workload within the startup limit.");

        // Idle: no appends, so everything here is the pattern's standing cost.
        var before = Snapshot(process, meters, counters);
        var fitzBefore = meter.Snapshot();
        var idleBroker = broker is null ? empty : await broker.ScrapeAsync(ct);
        var idleStarted = Stopwatch.GetTimestamp();
        var maxPending = 0L;

        while (Stopwatch.GetElapsedTime(idleStarted) < options.Idle)
        {
            maxPending = Math.Max(maxPending, ThreadPool.PendingWorkItemCount);
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }

        var elapsed = Stopwatch.GetElapsedTime(idleStarted).TotalSeconds;
        var after = Snapshot(process, meters, counters);
        await log.WriteAsync("idle", new
        {
            seconds = Math.Round(elapsed, 1),
            eventStoreReadsPerSecond = Rate(after.Reads - before.Reads, elapsed),
            readsPerWorkloadPerSecond = Math.Round((after.Reads - before.Reads) / elapsed / Math.Max(1, shape.Workloads), 3),
            checkpointLoadsPerSecond = Rate(after.CheckpointLoads - before.CheckpointLoads, elapsed),
            projectionBatchesPerSecond = Rate(after.Batches - before.Batches, elapsed),
            fitzPerSecond = FitzRequestMeter.Rates(fitzBefore, meter.Snapshot(), elapsed),
            reconnects = meter.Reconnects,
            processCpuPercent = Math.Round((after.Cpu - before.Cpu).TotalSeconds / elapsed / Environment.ProcessorCount * 100, 1),
            allocatedMegabytesPerSecond = Rate((after.Allocated - before.Allocated) / 1_048_576.0, elapsed),
            workingSetMegabytes = after.WorkingSet / 1_048_576,
            threads = after.Threads,
            maxThreadPoolPending = maxPending,
            brokerContainer = container is null ? null : await ScaleBroker.StatsAsync(container, ct),
            broker = broker is null ? null : BrokerMetrics.Delta(idleBroker, await broker.ScrapeAsync(ct), elapsed),
            faults = meters.Faults,
            exceptions = exceptions.Top(10)
        });

        // Wakeups: one append into a random tenant and area; every processor on that area must handle it.
        var random = new Random(shape.Tenants);
        var first = new List<double>();
        var all = new List<double>();
        var failures = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var sample = 0; sample < options.Samples; sample++)
        {
            var tenant = shape.Tenant(random.Next(shape.Tenants));
            var area = shape.Area(random.Next(shape.Areas));
            var id = Guid.NewGuid();
            var probe = observations.Track(id, shape.ProcessorsInArea(area));
            var aggregate = Uuid.CreateVersion4();
            probe.Appended = Stopwatch.GetTimestamp();
            string outcome;

            try
            {
                await host.Events.AppendAsync(new EventStreamAddress(tenant, area, aggregate.ToString()), 0,
                    [DomainEventSeed.Attach(new ScaleBenchmarkEvent(id), aggregate, 1)], ct);
                var waited = await Task.WhenAny(probe.Done, Task.Delay(options.Probe, ct));
                outcome = waited == probe.Done ? "handled" : "timed_out";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // An application write failing under the pattern's standing load is itself the measurement.
                outcome = ex.InnerException is null ? ex.GetType().Name : $"{ex.GetType().Name}/{ex.InnerException.GetType().Name}";
            }

            if (outcome == "handled")
            {
                await durability.VerifyAsync(tenant, area, id, options.Probe, ct);
                first.Add(Stopwatch.GetElapsedTime(probe.Appended, probe.First).TotalMilliseconds);
                all.Add(Stopwatch.GetElapsedTime(probe.Appended, probe.Last).TotalMilliseconds);
            }
            else
            {
                failures[outcome] = failures.GetValueOrDefault(outcome) + 1;
            }

            await log.WriteAsync("probe", new
            {
                sample,
                outcome,
                appendToFirstMs = outcome == "handled" ? Math.Round(first[^1], 1) : (double?)null,
                appendToAllMs = outcome == "handled" ? Math.Round(all[^1], 1) : (double?)null,
                handlers = shape.ProcessorsInArea(area)
            });
        }

        await log.WriteAsync("wakeup", new
        {
            options.Samples,
            failures,
            appendToFirstMs = Percentiles(first),
            appendToAllMs = Percentiles(all)
        });

        PatternScaleQualification.RequireAllProbesHandled("wakeup", options.Samples, failures);

        var stopped = await host.StopAsync();
        await log.WriteAsync("shutdown", new
        {
            seconds = Math.Round(stopped.TotalSeconds, 2),
            faults = meters.Faults,
            exceptions = exceptions.Top(10)
        });
    }

    /// <summary>Writes each phase to the console and appends it, flushed, to the JSON Lines artifact.</summary>
    internal sealed class PhaseLog(string path) : IAsyncDisposable
    {
        readonly StreamWriter _file = new(path, append: true) { AutoFlush = true };
        readonly long _started = Stopwatch.GetTimestamp();

        internal async Task WriteAsync(string phase, object value)
        {
            var line = JsonSerializer.Serialize(new { phase, at = Seconds(_started), value });
            Console.WriteLine(line);
            await _file.WriteLineAsync(line);
        }

        public ValueTask DisposeAsync() => _file.DisposeAsync();
    }

    static (long Reads, long CheckpointLoads, long Batches, TimeSpan Cpu, long Allocated, long WorkingSet, int Threads)
        Snapshot(Process process, PortiaMeters meters, ScaleCounters counters)
    {
        process.Refresh();
        return (meters.Reads, counters.CheckpointLoads, counters.Batches, process.TotalProcessorTime,
            GC.GetTotalAllocatedBytes(), process.WorkingSet64, process.Threads.Count);
    }

    static double Seconds(long started) => Math.Round(Stopwatch.GetElapsedTime(started).TotalSeconds, 1);

    static double Rate(double value, double seconds) => Math.Round(value / seconds, 1);

    static object Percentiles(List<double> values)
    {
        if (values.Count == 0)
            return new { count = 0 };

        values.Sort();
        return new
        {
            count = values.Count,
            p50 = Math.Round(At(0.50), 1),
            p95 = Math.Round(At(0.95), 1),
            max = Math.Round(values[^1], 1)
        };

        double At(double quantile) => values[Math.Min(values.Count - 1, (int)Math.Ceiling(quantile * values.Count) - 1)];
    }

    /// <summary>Listens to Portia's own instruments for event-store reads, active workloads, and runner faults.</summary>
    sealed class PortiaMeters : IDisposable
    {
        readonly MeterListener _listener = new();
        readonly ConcurrentDictionary<string, long> _faults = new(StringComparer.Ordinal);
        long _reads;
        long _active;

        internal PortiaMeters()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name is
                        "portia.event_store.operation.duration" or "portia.workload.active" or "portia.worker.failure")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag is { Key: "portia.operation", Value: "read" })
                        Interlocked.Increment(ref _reads);
                }
            });
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                if (instrument.Name == "portia.workload.active")
                {
                    Interlocked.Add(ref _active, value);
                    return;
                }

                var stage = "unknown";

                foreach (var tag in tags)
                {
                    if (tag.Key == "portia.stage")
                        stage = tag.Value?.ToString() ?? stage;
                }

                _faults.AddOrUpdate(stage, value, (_, existing) => existing + value);
            });
            _listener.Start();
        }

        internal long Reads => Interlocked.Read(ref _reads);
        internal long ActiveWorkloads => Interlocked.Read(ref _active);
        internal IReadOnlyDictionary<string, long> Faults => new Dictionary<string, long>(_faults);

        public void Dispose() => _listener.Dispose();
    }
}

/// <summary>Command-line options for <c>pattern-scale</c>.</summary>
sealed record PatternScaleOptions(
    int Tenants,
    int Projectors,
    int Reactors,
    int Areas,
    TimeSpan Limit,
    TimeSpan Startup,
    TimeSpan Idle,
    int Samples,
    TimeSpan Probe,
    int? ClientQueue,
    int? ClientInFlight,
    int? Quota,
    Uri? Endpoint,
    Uri? Metrics,
    string Artifacts,
    int? Workers,
    bool KillWorker,
    TimeSpan LeaseTtl,
    bool Qualify,
    bool Containers,
    string? PriorWorkerAssembly,
    int? Victim,
    bool RestartBroker)
{
    const string Usage = """
        pattern-scale [--smoke] [--tenants N] [--projectors N] [--reactors N] [--areas N]
                      [--limit S] [--startup S] [--idle S] [--samples N] [--probe S]
                      [--client-queue N] [--client-in-flight N] [--quota N]
                      [--endpoint ws://host:port/ws] [--metrics http://host:port/metrics] [--artifacts DIR]
                      [--workers N] [--kill-worker] [--lease-ttl S] [--qualify] [--containers]
                      [--restart-broker]
                      [--prior-worker PATH --victim 0|1]
        """;

    internal static PatternScaleOptions Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var smoke = false;
        var kill = false;
        var qualify = false;
        var containers = false;
        var restart = false;

        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--smoke")
                smoke = true;
            else if (args[index] == "--kill-worker")
                kill = true;
            else if (args[index] == "--restart-broker")
                restart = true;
            else if (args[index] == "--qualify")
                qualify = true;
            else if (args[index] == "--containers")
                containers = true;
            else if (args[index].StartsWith("--", StringComparison.Ordinal) && index + 1 < args.Length)
                values[args[index][2..]] = args[++index];
            else
                throw new ArgumentException($"Unrecognized argument '{args[index]}'.{Environment.NewLine}{Usage}");
        }

        var options = new PatternScaleOptions(
            Tenants: Int("tenants", smoke ? 2 : qualify ? 1000 : 10),
            Projectors: Int("projectors", smoke ? 4 : 215),
            Reactors: Int("reactors", smoke ? 4 : 258),
            Areas: Int("areas", smoke ? 2 : 40),
            Limit: Seconds("limit", smoke ? 60 : qualify ? 6000 : 180),
            Startup: Seconds("startup", smoke ? 30 : qualify ? 900 : 90),
            Idle: Seconds("idle", smoke ? 5 : 20),
            Samples: Int("samples", smoke ? 3 : 10),
            Probe: Seconds("probe", 10),
            ClientQueue: Optional("client-queue"),
            ClientInFlight: Optional("client-in-flight"),
            Quota: Optional("quota"),
            Endpoint: values.Remove("endpoint", out var endpoint) ? new Uri(endpoint) : null,
            Metrics: values.Remove("metrics", out var metricsUri) ? new Uri(metricsUri) : null,
            Artifacts: values.Remove("artifacts", out var artifacts) ? artifacts : Path.Combine("artifacts", "pattern-scale"),
            Workers: Optional("workers") ?? (qualify ? 8 : null),
            KillWorker: kill || qualify,
            LeaseTtl: Seconds("lease-ttl", 10),
            Qualify: qualify,
            Containers: containers || qualify,
            PriorWorkerAssembly: values.Remove("prior-worker", out var priorWorker) ? Path.GetFullPath(priorWorker) : null,
            Victim: Optional("victim"),
            RestartBroker: restart);

        if (values.Count > 0)
            throw new ArgumentException($"Unknown options: {string.Join(", ", values.Keys)}.{Environment.NewLine}{Usage}");

        if (options.Projectors is < 0 or > 1000 || options.Reactors is < 0 or > 1000 || options.Areas < 1 ||
            options.Areas > Math.Max(options.Projectors, options.Reactors) || options.Tenants < 1 ||
            (long)options.Tenants * (options.Projectors + options.Reactors) > int.MaxValue)
        {
            throw new ArgumentException("Use 0-1,000 projectors and reactors, at least one processor per area and at least one tenant.");
        }

        if (options.Workers < 1 || options.Samples < 1 || options.Probe <= TimeSpan.Zero || options.Startup <= TimeSpan.Zero ||
            options.Limit <= TimeSpan.Zero || options.LeaseTtl <= TimeSpan.Zero || options.Idle < TimeSpan.Zero)
        {
            throw new ArgumentException("Use positive worker and probe counts and timeouts, and a nonnegative idle period.");
        }

        if (options.KillWorker && options.Workers is null or < 2)
            throw new ArgumentException("--kill-worker requires at least two workers.");

        if (options.PriorWorkerAssembly is { } prior)
        {
            if (options.Workers != 2 || !options.KillWorker || options.Containers ||
                options.Victim is not (0 or 1) || !File.Exists(prior))
            {
                throw new ArgumentException("--prior-worker requires an existing assembly, two local workers, " +
                    "--kill-worker, and --victim 0 (prior) or 1 (current).");
            }
        }
        else if (options.Victim is not null)
        {
            throw new ArgumentException("--victim requires --prior-worker.");
        }

        if (options.Workers is not null && options.Quota is not null)
            throw new ArgumentException("--quota is a separate single-process measurement.");

        if (options.Containers && (options.Workers is null || options.Endpoint is not null))
            throw new ArgumentException("--containers requires --workers, the dedicated benchmark broker and KV checkpoints.");

        // A prior worker build does not report how many processors have started again.
        if (options.RestartBroker && (options.Workers is null || options.Endpoint is not null || options.PriorWorkerAssembly is not null))
            throw new ArgumentException("--restart-broker requires --workers, the dedicated benchmark broker and current workers.");

        if (options.Qualify && (smoke || options.Tenants != 1000 || options.Projectors != 215 || options.Reactors != 258 ||
                                options.Areas != 40 || options.Workers != 8 || options.Limit <= TimeSpan.FromMinutes(30)))
        {
            throw new ArgumentException("--qualify requires 1,000 tenants, 215 projectors, 258 reactors, 40 areas, eight workers and time for startup, a 30-minute soak and recovery.");
        }

        return options;

        int Int(string name, int fallback) => Optional(name) ?? fallback;

        TimeSpan Seconds(string name, int fallback) => TimeSpan.FromSeconds(Int(name, fallback));

        int? Optional(string name) => values.Remove(name, out var value)
            ? int.Parse(value, CultureInfo.InvariantCulture)
            : null;
    }

    // Favor earlier compaction and bound glibc arenas on a half-CPU worker. The host can
    // expose many more CPUs than its quota would suggest.
    internal string[] WorkerEnvironment => Containers
        ? ["DOTNET_GCConserveMemory=9", "DOTNET_GCHighMemPercent=0x46", "MALLOC_ARENA_MAX=2"]
        : [];

    internal object Describe() => new
    {
        Tenants,
        Projectors,
        Reactors,
        Areas,
        limitSeconds = Limit.TotalSeconds,
        startupSeconds = Startup.TotalSeconds,
        idleSeconds = Idle.TotalSeconds,
        Samples,
        probeSeconds = Probe.TotalSeconds,
        ClientQueue,
        ClientInFlight,
        Quota,
        Workers,
        KillWorker,
        leaseTtlSeconds = LeaseTtl.TotalSeconds,
        Qualify,
        Containers,
        PriorWorkerAssembly,
        Victim,
        RestartBroker,
        workerEnvironment = WorkerEnvironment
    };
}

/// <summary>Starts and inspects the dedicated benchmark broker through the Docker CLI.</summary>
sealed record ScaleBroker(Uri Endpoint, Uri Metrics, string Container, string Image)
{
    const string Project = "portia-pattern-scale";
    internal const string Network = Project + "_default";

    internal static async Task<ScaleBroker> EnsureAsync(CancellationToken ct)
    {
        var compose = FindCompose();
        await DockerAsync(ct, "compose", "-p", Project, "-f", compose, "up", "-d", "--wait", "fitz");
        var container = (await DockerAsync(ct, "compose", "-p", Project, "-f", compose, "ps", "-q", "fitz")).Trim();
        var image = (await DockerAsync(ct, "inspect", "--format", "{{.Image}}", container)).Trim();
        var port = Environment.GetEnvironmentVariable("FITZ_PERFORMANCE_PORT") ?? "40902";
        var metrics = Environment.GetEnvironmentVariable("FITZ_PERFORMANCE_METRICS_PORT") ?? "40903";
        return new ScaleBroker(new Uri($"ws://127.0.0.1:{port}/ws"), new Uri($"http://127.0.0.1:{metrics}/metrics"),
            container, image);
    }

    internal static async Task<string> StatsAsync(string container, CancellationToken ct) =>
        (await DockerAsync(ct, "stats", "--no-stream", "--format", "{{.CPUPerc}} {{.MemUsage}}", container)).Trim();

    static string FindCompose()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "bench", "fitz-performance.compose.yaml");

            if (File.Exists(candidate))
                return candidate;
        }

        throw new InvalidOperationException("bench/fitz-performance.compose.yaml was not found above the benchmark binaries.");
    }

    internal static async Task<string> DockerAsync(CancellationToken ct, params string[] arguments)
    {
        using var docker = Process.Start(new ProcessStartInfo("docker", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        var output = docker.StandardOutput.ReadToEndAsync(ct);
        var error = docker.StandardError.ReadToEndAsync(ct);
        await docker.WaitForExitAsync(ct);

        return docker.ExitCode == 0
            ? await output
            : throw new InvalidOperationException($"docker {string.Join(' ', arguments)} failed: {await error}");
    }
}
