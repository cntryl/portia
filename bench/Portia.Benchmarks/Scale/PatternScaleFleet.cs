using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Cntryl.Fitz;
using Cntryl.Portia.Testing;

namespace Cntryl.Portia;

/// <summary>
///     Runs one shape across several worker processes sharing a broker. The coordinator starts the workers,
///     measures startup until their owned workloads cover the shape, the idle cost, append-to-handled latency
///     across processes, and optionally the recovery after one worker is killed.
/// </summary>
static partial class PatternScaleFleet
{
    const string WorkerCommand = "pattern-scale-worker";
    const string LeaseExpirations = "fitz_lease_forced_releases_total";

    internal sealed record InstallationResult(
        int Routes,
        long Ready,
        int VerifiedWritesAndEffects,
        long Handled,
        long EffectBatches,
        long EventBodyBytes,
        long FilteredReads,
        long PeakMemoryBytes,
        bool LimitsVerified,
        long? LeaseLosses,
        IReadOnlyDictionary<string, long> ProcessorErrors,
        TimeSpan Emit,
        TimeSpan CatchUp,
        int VerifiedCommandOutcomes,
        ScaleCommandLatency Commands,
        long ReactorCheckpointCommits,
        long ProjectorCheckpointCommits
    );

    internal static async Task<InstallationResult> QualifyInstallationAsync(
        ScaleShape shape,
        Uri endpoint,
        int eventCount,
        int apiRoutes,
        int? maximumConcurrentPasses,
        CancellationToken ct,
        InstallationReadMode readMode = InstallationReadMode.Standard,
        int commandReactors = 0
    )
    {
        var installation = new ScaleInstallation(shape, eventCount, apiRoutes, maximumConcurrentPasses, readMode,
            commandReactors);
        var options = PatternScaleOptions.Parse(["--workers", "1", "--containers"]);
        await using var client = new FitzClient(new ClientConfig(endpoint) { Timeout = TimeSpan.FromSeconds(30) });
        await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(90)), ct);
        var durability = new PatternScaleDurability(client, shape, ScaleHost.CreateEventStore(client));
        var started = Stopwatch.GetTimestamp();
        var worker = Worker.Start(0, shape, endpoint, options, new ConcurrentDictionary<Guid, ProbeState>(), installation);
        (long CaughtUp, int Effects, int Commands) verified;
        Exception? failure = null;

        try
        {
            while (worker.InstallationEmit is null || !AllReady([worker], shape.Workloads))
            {
                EnsureNoUnexpectedExits([worker], "installation startup");
                await worker.WaitForSampleAsync(ct);
            }

            verified = await durability.VerifyInstallationAsync(installation, ct);
            await worker.WaitForSampleAsync(ct);
            EnsureNoUnexpectedExits([worker], "installation catch-up");
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            try
            {
                await worker.StopAsync();
            }
            catch (Exception) when (failure is not null)
            {
                // Cleanup must not replace a failed installation.
            }
        }

        if (worker.ExitCode != 0 || worker.ContainerOomKilled || worker.ContainerRestartCount != 0)
            throw new InvalidOperationException($"Installation worker did not exit cleanly: {worker.Describe()}, {worker.LastError}");

        return new InstallationResult(worker.ApiRoutes, worker.Ready, verified.Effects, worker.Handled, worker.EffectBatches,
            worker.EventBodyBytes, worker.FilteredReads, worker.PeakCgroupMemory,
            worker.HasExpectedLimits, worker.LeaseLossReports, worker.ProcessorErrors, worker.InstallationEmit!.Value,
            Stopwatch.GetElapsedTime(started, verified.CaughtUp), verified.Commands, worker.Commands!,
            worker.ReactorCheckpointCommits, worker.ProjectorCheckpointCommits);
    }

    internal static async Task RunAsync(
        PatternScaleOptions options,
        Uri endpoint,
        ScaleBroker? broker,
        PatternScaleBenchmark.PhaseLog log,
        CancellationToken ct
    )
    {
        var shape = new ScaleShape($"scale-{Guid.NewGuid():N}"[..20], options.Projectors, options.Reactors,
            options.Areas, options.Tenants);
        var metrics = (options.Metrics ?? broker?.Metrics) is { } uri ? new BrokerMetrics(uri) : null;
        var empty = new Dictionary<string, (string Type, double Value)>(StringComparer.Ordinal);
        await log.WriteAsync("row", new
        {
            shape.Tenants,
            shape.Projectors,
            shape.Reactors,
            shape.Areas,
            shape.Workloads,
            options.Workers,
            leaseTtlSeconds = options.LeaseTtl.TotalSeconds
        });

        var startupBroker = metrics is null ? empty : await metrics.ScrapeAsync(ct);
        var random = new Random(shape.Tenants);
        var probes = new ConcurrentDictionary<Guid, ProbeState>();
        var workers = new List<Worker>();
        var count = options.Workers!.Value;
        var starts = options.Qualify ? 3 : 1;
        long peak = 0;

        try
        {
            for (var round = 1; round <= starts; round++)
            {
                var started = Stopwatch.GetTimestamp();

                for (var index = 0; index < count; index++)
                    workers.Add(Worker.Start(index, shape, endpoint, options, probes));

                // Active ownership precedes the first bounded pass. Wait for both instruments
                // before measuring idle cost or appending to a newly assigned pattern.
                var reported = started;
                var allActive = false;

                while (Stopwatch.GetElapsedTime(started) < options.Startup)
                {
                    EnsureNoUnexpectedExits(workers, "startup");
                    peak = Math.Max(peak, Active(workers));

                    if (!allActive && Active(workers) >= shape.Workloads)
                    {
                        allActive = true;
                        await log.WriteAsync("startup", new
                        {
                            round,
                            active = Active(workers),
                            expected = shape.Workloads,
                            peakActive = peak,
                            seconds = Seconds(started),
                            perWorker = workers.Select(worker => worker.Describe())
                        });
                    }

                    if (AllReady(workers, shape.Workloads))
                        break;

                    if (Stopwatch.GetElapsedTime(reported) >= TimeSpan.FromSeconds(15))
                    {
                        await log.WriteAsync("startup.progress", new
                        {
                            round,
                            active = Active(workers),
                            ready = Ready(workers),
                            perWorker = workers.Select(worker => worker.Describe())
                        });
                        reported = Stopwatch.GetTimestamp();
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                }

                var allReady = AllReady(workers, shape.Workloads);
                await log.WriteAsync("readiness", new
                {
                    round,
                    reachedAllReady = allReady,
                    active = Active(workers),
                    ready = Ready(workers),
                    expected = shape.Workloads,
                    seconds = Seconds(started),
                    perWorker = workers.Select(worker => worker.Describe()),
                    broker = metrics is null ? null
                        : BrokerMetrics.Delta(startupBroker, await metrics.ScrapeAsync(ct), Stopwatch.GetElapsedTime(started).TotalSeconds)
                });

                if (!allReady)
                    throw new TimeoutException($"Cold start {round} did not complete initial catch-up within the startup limit.");

                if (options.Qualify)
                    RequireHeadroom(workers, count);

                if (round == starts)
                    break;

                await StopWorkersAsync(workers, log);
                await Task.Delay(options.LeaseTtl, ct);
                startupBroker = metrics is null ? empty : await metrics.ScrapeAsync(ct);
                peak = 0;
            }

            // Idle: the standing cost across the fleet.
            var idleBroker = metrics is null ? empty : await metrics.ScrapeAsync(ct);
            var cpuBefore = workers.Select(worker => worker.CpuSeconds).ToArray();
            var idleStarted = Stopwatch.GetTimestamp();

            // Rates per 10 s show when catch-up after startup ends and the standing cost begins.
            var series = new List<object>();
            var slice = idleBroker;
            var sliceStarted = Stopwatch.GetTimestamp();

            while (Stopwatch.GetElapsedTime(idleStarted) < options.Idle)
            {
                EnsureNoUnexpectedExits(workers, "idle");
                peak = Math.Max(peak, Active(workers));
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);

                if (metrics is null || Stopwatch.GetElapsedTime(sliceStarted) < TimeSpan.FromSeconds(10))
                    continue;

                var now = await metrics.ScrapeAsync(ct);
                var seconds = Stopwatch.GetElapsedTime(sliceStarted).TotalSeconds;
                series.Add(new
                {
                    at = Seconds(idleStarted),
                    requestsPerSecond = Math.Round((now.GetValueOrDefault("fitz_messages_received_total").Value -
                                                    slice.GetValueOrDefault("fitz_messages_received_total").Value) / seconds)
                });
                slice = now;
                sliceStarted = Stopwatch.GetTimestamp();
            }

            var elapsed = Stopwatch.GetElapsedTime(idleStarted).TotalSeconds;
            await log.WriteAsync("idle", new
            {
                seconds = Math.Round(elapsed, 1),
                active = Active(workers),
                peakActive = peak,
                series,
                workerCpuPercent = workers.Select((worker, index) =>
                    Math.Round((worker.CpuSeconds - cpuBefore[index]) / elapsed / Environment.ProcessorCount * 100, 1)),
                perWorker = workers.Select(worker => worker.Describe()),
                brokerContainer = broker is null ? null : await ScaleBroker.StatsAsync(broker.Container, ct),
                broker = metrics is null ? null : BrokerMetrics.Delta(idleBroker, await metrics.ScrapeAsync(ct), elapsed)
            });

            // Probes: append from the coordinator; every processor on the area must handle it in some worker.
            await using var client = new FitzClient(new ClientConfig(endpoint) { Timeout = TimeSpan.FromSeconds(30) });
            await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), ct);
            var events = new FitzEventStore(client.Stream, new JsonDomainEventSerializer(
                new DomainEventTypeCatalog().Register<ScaleBenchmarkEvent>(1, "benchmark.scale_event"),
                null, ScaleBenchmarkJsonContext.Default.Options));
            var durability = new PatternScaleDurability(client, shape, events);
            await ProbeAsync("wakeup", shape, options, events, probes, log, durability, random, ct);

            if (metrics is not null)
            {
                var afterLoad = await metrics.ScrapeAsync(ct);
                double? leaseExpirations = startupBroker.TryGetValue(LeaseExpirations, out var before) &&
                                           afterLoad.TryGetValue(LeaseExpirations, out var after)
                    ? after.Value - before.Value
                    : null;
                await log.WriteAsync("load", new { leaseExpirations });
            }

            if (options.Qualify)
            {
                var soakStarted = Stopwatch.GetTimestamp();
                var nextProbe = TimeSpan.FromMinutes(1);

                while (Stopwatch.GetElapsedTime(soakStarted) < TimeSpan.FromHours(1))
                {
                    EnsureNoUnexpectedExits(workers, "soak");

                    if (Stopwatch.GetElapsedTime(soakStarted) >= nextProbe)
                    {
                        await ProbeAsync("soak.probe", shape, options, events, probes, log, durability, random, ct);
                        await log.WriteAsync("soak.progress", new
                        {
                            elapsedSeconds = Seconds(soakStarted),
                            perWorker = workers.Select(worker => worker.Describe())
                        });
                        RequireHeadroom(workers, count);
                        nextProbe += TimeSpan.FromMinutes(1);
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }

                await log.WriteAsync("soak.complete", new { seconds = Seconds(soakStarted) });
            }

            EnsureNoUnexpectedExits(workers, "probes");

            if (options.RestartBroker)
            {
                await RestartBrokerAsync(broker!, metrics!, client, shape, options, workers, events, probes, durability,
                    log, random, ct);
                await ProbeAsync("wakeup.after_restart", shape, options, events, probes, log, durability, random, ct);
            }

            if (options.KillWorker)
            {

                // Recovery: the survivors must re-own the killed worker's shards and catch them up.
                // Kill the worker owning the most work, so recovery moves real shards.
                var victim = options.Victim is { } index
                    ? workers[index] : workers.OrderByDescending(worker => worker.Active).First();
                var verifyTakeover = options.Containers || options.PriorWorkerAssembly is not null;

                if (verifyTakeover)
                {
                    if (victim.Active == 0)
                        throw new InvalidOperationException("The selected worker has no workloads to hand off.");

                    await durability.PrepareTakeoverAsync(victim.Index, workers.Count, options.Probe, ct);
                }

                if (options.Qualify)
                {
                    // Include the final ordinary probe in the kernel high-water marks. The
                    // survivors can use the reserve once the deliberately killed owner is gone.
                    await Task.WhenAll(workers.Select(worker => worker.WaitForSampleAsync(ct)));
                    RequireHeadroom(workers, count);
                }

                EnsureNoUnexpectedExits(workers, "before loss");
                await log.WriteAsync("loss", new
                {
                    worker = victim.Index,
                    active = victim.Active,
                    verifiedEffects = durability.EffectCount,
                    perWorker = workers.Select(worker => worker.Describe())
                });

                var killed = Stopwatch.GetTimestamp();
                await victim.KillAsync();
                var survivors = workers.Where(worker => !ReferenceEquals(worker, victim)).ToList();
                var recovered = false;
                var survivorPeak = 0L;
                var lastReport = killed;

                while (Stopwatch.GetElapsedTime(killed) < options.LeaseTtl + options.Startup)
                {
                    EnsureNoUnexpectedExits(survivors, "recovery");
                    survivorPeak = Math.Max(survivorPeak, Active(survivors));

                    if (Stopwatch.GetElapsedTime(lastReport) >= TimeSpan.FromSeconds(15))
                    {
                        await log.WriteAsync("recovery.progress", new
                        {
                            active = Active(survivors),
                            ready = Ready(survivors),
                            perWorker = survivors.Select(worker => worker.Describe())
                        });
                        lastReport = Stopwatch.GetTimestamp();
                    }

                    if (AllReady(survivors, shape.Workloads))
                    {
                        recovered = true;
                        break;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                }

                await log.WriteAsync("recovery", new
                {
                    recovered,
                    seconds = Seconds(killed),
                    active = Active(survivors),
                    ready = Ready(survivors),
                    expected = shape.Workloads,
                    peakActive = survivorPeak,
                    perWorker = survivors.Select(worker => worker.Describe())
                });

                PatternScaleQualification.RequireRecovery(recovered, Ready(survivors), shape.Workloads);

                if (verifyTakeover)
                {
                    await durability.VerifyTakeoverAsync(options.Probe, ct);
                    await log.WriteAsync("takeover", new
                    {
                        verifiedEffects = durability.EffectCount,
                        staleProjectionRejected = shape.Projectors > 0,
                        staleCheckpointRejected = shape.Reactors > 0
                    });
                }

                await ProbeAsync("wakeup.after_recovery", shape, options, events, probes, log, durability, random, ct);
                EnsureNoUnexpectedExits(survivors, "post-recovery probes");
            }
        }
        finally
        {
            if (workers.Count > 0)
                await StopWorkersAsync(workers, log);
        }
    }

    static void RequireHeadroom(List<Worker> workers, int expected)
    {
        PatternScaleQualification.RequireMemoryHeadroom(workers.Select(worker =>
            (worker.PeakCgroupMemory, worker.HasExpectedLimits)), expected);

        foreach (var worker in workers)
        {
            if (worker.OomEvents != 0)
                throw new InvalidOperationException($"Worker {worker.Index} did not report zero cgroup OOM events ({worker.OomEvents}).");
        }
    }

    static async Task StopWorkersAsync(List<Worker> workers, PatternScaleBenchmark.PhaseLog log)
    {
        var stopping = Stopwatch.GetTimestamp();
        var batch = workers.ToArray();
        workers.Clear();
        await Task.WhenAll(batch.Select(worker => worker.StopAsync()));
        await log.WriteAsync("shutdown", new
        {
            seconds = Seconds(stopping),
            exitCodes = batch.Select(worker => worker.ExitCode),
            leaseLossReports = batch.Select(worker => worker.LeaseLossReports),
            errors = batch.Select(worker => worker.LastError),
            containers = batch.Where(worker => worker.ContainerName is not null).Select(worker => new
            {
                worker.Index,
                worker.Image,
                worker.ContainerOomKilled,
                worker.ContainerRestartCount
            })
        });

        if (batch.Any(worker => worker.ContainerOomKilled || worker.ContainerRestartCount != 0 ||
            (worker.Killed ? worker.ContainerName is not null && worker.ExitCode != 137 : worker.ExitCode != 0)))
        {
            throw new InvalidOperationException("Scale worker had an OOM kill, restart or unexpected exit.");
        }
    }

    static async Task ProbeAsync(
        string phase,
        ScaleShape shape,
        PatternScaleOptions options,
        FitzEventStore events,
        ConcurrentDictionary<Guid, ProbeState> probes,
        PatternScaleBenchmark.PhaseLog log,
        PatternScaleDurability durability,
        Random random,
        CancellationToken ct
    )
    {
        var first = new List<double>();
        var all = new List<double>();
        var durable = new List<double>();
        var failures = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var sample = 0; sample < options.Samples; sample++)
        {
            var tenant = shape.Tenant(random.Next(shape.Tenants));
            var area = shape.Area(random.Next(shape.Areas));
            var id = Guid.NewGuid();
            var probe = probes[id] = new ProbeState(shape.ProcessorsInArea(area));
            var aggregate = Uuid.CreateVersion4();
            long committed = 0;
            string outcome;

            try
            {
                probe.Appended = DateTimeOffset.UtcNow.UtcTicks;
                await events.AppendAsync(new EventStreamAddress(tenant, area, aggregate.ToString()), 0,
                    [DomainEventSeed.Attach(new ScaleBenchmarkEvent(id), aggregate, 1)], ct);
                committed = Stopwatch.GetTimestamp();
                outcome = await Task.WhenAny(probe.Done.Task, Task.Delay(options.Probe, ct)) == probe.Done.Task
                    ? "handled"
                    : "timed_out";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                outcome = ex.GetType().Name;
            }

            if (outcome == "handled")
            {
                await durability.VerifyAsync(tenant, area, id, options.Probe, ct);
                durable.Add(Stopwatch.GetElapsedTime(committed).TotalMilliseconds);
                first.Add(TimeSpan.FromTicks(probe.First - probe.Appended).TotalMilliseconds);
                all.Add(TimeSpan.FromTicks(probe.Last - probe.Appended).TotalMilliseconds);
            }
            else
            {
                failures[outcome] = failures.GetValueOrDefault(outcome) + 1;
            }
        }

        await log.WriteAsync(phase, new
        {
            options.Samples,
            verifiedEffects = durability.EffectCount,
            failures,
            appendToFirstMs = Percentiles(first),
            appendToAllMs = Percentiles(all),
            commitToVerifiedMs = Percentiles(durable),
            duplicateHandling = probes.Values.Sum(probe => Math.Max(0, probe.Handled - probe.Expected))
        });

        PatternScaleQualification.RequireAllProbesHandled(phase, options.Samples, failures);
    }

    /// <summary>The worker process: hosts every workload of the shape and reports on standard output.</summary>
    internal static async Task<int> WorkerAsync(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var index = 0; index + 1 < args.Length; index += 2)
            values[args[index].TrimStart('-')] = args[index + 1];

        var shape = new ScaleShape(values["run"], Int("projectors"), Int("reactors"), Int("areas"), Int("tenants"));
        var worker = Int("worker");
        var installation = values.ContainsKey("installation-events")
            ? new ScaleInstallation(shape, Int("installation-events"), Int("api-routes"),
                values.ContainsKey("installation-passes") ? Int("installation-passes") : null,
                values.TryGetValue("installation-read-mode", out var readMode)
                    ? Enum.Parse<InstallationReadMode>(readMode) : InstallationReadMode.Standard,
                values.ContainsKey("installation-command-reactors") ? Int("installation-command-reactors") : 0)
            : null;
        var output = new Lock();
        using var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            // The coordinator closes standard input to stop the worker.
            _ = await Console.In.ReadToEndAsync(stop.Token);
            await stop.CancelAsync();
        });

        void Write(object line)
        {
            var json = JsonSerializer.Serialize(line);

            lock (output)
                Console.Out.WriteLine(json);
        }

        await using var client = new FitzClient(new ClientConfig(new Uri(values["endpoint"])) { Timeout = TimeSpan.FromSeconds(30) });
        await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), stop.Token);
        await using var coordination = new FitzClient(new ClientConfig(new Uri(values["endpoint"])) { Timeout = TimeSpan.FromSeconds(30) });
        await coordination.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(15)), stop.Token);
        var observations = installation is null
            ? new ScaleObservations(id => Write(new { kind = "handled", worker, probe = id, at = DateTimeOffset.UtcNow.UtcTicks }))
            : new ScaleObservations();
        var counters = new ScaleCounters();
        var exceptions = new ExceptionCountingLoggerProvider();
        using var meters = new WorkloadCounts();
        await using var host = new ScaleHost(client, shape, observations, counters, exceptions,
            TimeSpan.FromSeconds(Int("lease-ttl")), coordination, worker, installation);
        await host.StartAsync(stop.Token);
        var process = Process.GetCurrentProcess();

        try
        {
            while (!stop.IsCancellationRequested)
            {
                process.Refresh();
                Write(new
                {
                    kind = "status",
                    worker,
                    active = meters.Active,
                    ready = meters.Ready,
                    readyStarts = meters.ReadyStarts,
                    routeCount = host.ApiRouteCount,
                    installationEmitTicks = installation?.Emit?.Ticks ?? 0,
                    handled = counters.Handled,
                    effectBatches = counters.EffectBatches,
                    eventBodyBytes = host.InstallationReads?.EventBodyBytes ?? 0,
                    filteredReads = host.InstallationReads?.FilteredReads ?? 0,
                    cpuSeconds = process.TotalProcessorTime.TotalSeconds,
                    workingSetMegabytes = process.WorkingSet64 / 1_048_576,
                    cgroupMemoryBytes = CgroupValue("memory.current"),
                    cgroupPeakMemoryBytes = CgroupValue("memory.peak"),
                    cgroupOomEvents = CgroupOomEvents(),
                    cgroupMemoryLimitBytes = CgroupValue("memory.max"),
                    cgroupCpuMax = CgroupText("cpu.max"),
                    cgroupSwapMaxBytes = CgroupValue("memory.swap.max"),
                    managedHeapBytes = GC.GetTotalMemory(false),
                    managedCommittedBytes = GC.GetGCMemoryInfo().TotalCommittedBytes,
                    gcPauseMilliseconds = GC.GetTotalPauseDuration().TotalMilliseconds,
                    allocatedBytes = GC.GetTotalAllocatedBytes(),
                    exceptions = exceptions.Top(5),
                    samples = exceptions.Samples(3)
                });
                await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }

        Write(new { kind = "lease-losses", count = exceptions.LeaseLosses });
        _ = await host.StopAsync();

        if (installation is not null)
        {
            Write(new
            {
                kind = "installation-totals",
                commands = host.CommandTimings.Summarize(),
                reactorCheckpointCommits = meters.ReactorCheckpointCommits,
                projectorCheckpointCommits = meters.ProjectorCheckpointCommits
            });
        }

        return 0;

        int Int(string name) => int.Parse(values[name], CultureInfo.InvariantCulture);
    }

    static long CgroupValue(string name)
    {
        var value = CgroupText(name);
        return long.TryParse(value, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
    }

    static string CgroupText(string name)
    {
        try
        {
            return File.ReadAllText(Path.Combine("/sys/fs/cgroup", name)).Trim();
        }
        catch (IOException)
        {
            return "";
        }
    }

    static long CgroupOomEvents()
    {
        foreach (var line in CgroupText("memory.events").Split('\n'))
        {
            if (line.StartsWith("oom ", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(4), CultureInfo.InvariantCulture, out var count))
            {
                return count;
            }
        }

        return -1;
    }

    static long Active(IEnumerable<Worker> workers) => workers.Where(worker => !worker.Killed).Sum(worker => worker.Active);

    static void EnsureNoUnexpectedExits(IEnumerable<Worker> workers, string phase)
    {
        var failed = workers.FirstOrDefault(worker => worker.UnexpectedExit);

        if (failed is not null)
            throw new InvalidOperationException($"Worker {failed.Index} exited unexpectedly during {phase}: {failed.LastError}");
    }

    static long Ready(IEnumerable<Worker> workers) => workers.Where(worker => !worker.Killed).Sum(worker => worker.Ready);

    static bool AllReady(IReadOnlyCollection<Worker> workers, int expected) =>
        Active(workers) == expected && Ready(workers) == expected;

    static double Seconds(long started) => Math.Round(Stopwatch.GetElapsedTime(started).TotalSeconds, 1);

    static object Percentiles(List<double> values)
    {
        if (values.Count == 0)
            return new { count = 0 };

        values.Sort();
        return new
        {
            count = values.Count,
            p50 = Math.Round(values[(values.Count - 1) / 2], 1),
            p95 = Math.Round(values[Math.Min(values.Count - 1, (int)Math.Ceiling(0.95 * values.Count) - 1)], 1),
            p99 = Math.Round(values[Math.Min(values.Count - 1, (int)Math.Ceiling(0.99 * values.Count) - 1)], 1),
            max = Math.Round(values[^1], 1)
        };
    }

    sealed class ProbeState(int expected)
    {
        int _handled;

        internal int Expected { get; } = expected;
        internal int Handled => Volatile.Read(ref _handled);
        internal long Appended { get; set; }
        internal long First { get; private set; }
        internal long Last { get; private set; }
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Record(long at)
        {
            lock (this)
            {
                if (First == 0 || at < First)
                    First = at;

                Last = Math.Max(Last, at);
            }

            if (Interlocked.Increment(ref _handled) == Expected)
                _ = Done.TrySetResult();
        }
    }

    sealed class Worker
    {
        readonly Process _process;
        readonly Task _reader;
        readonly Task _errors;
        long _samples;
        long _active;
        long _ready;
        long _readyStarts;
        double _cpu;
        long _workingSet;
        long _cgroupMemory;
        long _peakCgroupMemory;
        long _oomEvents = -1;
        double _gcPauseMilliseconds;
        long _managedHeap;
        long _managedCommitted;
        long _allocated;
        long _memoryLimit;
        long _swapLimit;
        string? _cpuLimit;
        string? _exceptions;
        int _apiRoutes;
        long _installationEmitTicks;
        long _handled;
        long _effectBatches;
        long _eventBodyBytes;
        long _filteredReads;
        IReadOnlyDictionary<string, long> _processorErrors = new Dictionary<string, long>();

        Worker(Process process, int index, ConcurrentDictionary<Guid, ProbeState> probes)
        {
            _process = process;
            Index = index;
            _reader = Task.Run(() => ReadAsync(probes));
            _errors = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                    LastError = line;
            });
        }

        internal int Index { get; }
        internal string? ContainerName { get; set; }
        internal long Active => Interlocked.Read(ref _active);
        internal long Ready => Interlocked.Read(ref _ready);
        internal long ReadyStarts => Interlocked.Read(ref _readyStarts);
        internal int ApiRoutes => Volatile.Read(ref _apiRoutes);
        internal long Handled => Interlocked.Read(ref _handled);
        internal long EffectBatches => Interlocked.Read(ref _effectBatches);
        internal long EventBodyBytes => Interlocked.Read(ref _eventBodyBytes);
        internal long FilteredReads => Interlocked.Read(ref _filteredReads);
        internal IReadOnlyDictionary<string, long> ProcessorErrors => Volatile.Read(ref _processorErrors);

        internal TimeSpan? InstallationEmit
        {
            get
            {
                var ticks = Interlocked.Read(ref _installationEmitTicks);
                return ticks == 0 ? null : TimeSpan.FromTicks(ticks);
            }
        }

        internal double CpuSeconds => Volatile.Read(ref _cpu);
        internal long CgroupMemory => Interlocked.Read(ref _cgroupMemory);
        internal long PeakCgroupMemory => Interlocked.Read(ref _peakCgroupMemory);
        internal long OomEvents => Interlocked.Read(ref _oomEvents);
        internal bool UnexpectedExit => !Killed && (_process.HasExited || _reader.IsCompleted);
        internal string? Image { get; private set; }
        internal bool HasExpectedLimits => _memoryLimit == 512L * 1_048_576 && _swapLimit == 0 && _cpuLimit == "50000 100000";
        internal bool Killed { get; private set; }
        internal string? LastError { get; private set; }
        internal int? ExitCode { get; private set; }
        internal long? LeaseLossReports { get; private set; }
        internal ScaleCommandLatency? Commands { get; private set; }
        internal long ReactorCheckpointCommits { get; private set; }
        internal long ProjectorCheckpointCommits { get; private set; }

        internal static Worker Start(
            int index,
            ScaleShape shape,
            Uri endpoint,
            PatternScaleOptions options,
            ConcurrentDictionary<Guid, ProbeState> probes,
            ScaleInstallation? installation = null
        )
        {
            var assembly = index == 0 && options.PriorWorkerAssembly is { } prior
                ? prior : typeof(PatternScaleFleet).Assembly.Location;
            var containerName = $"portia-scale-{shape.Run}-{index}";
            var info = new ProcessStartInfo(options.Containers ? "docker" : "dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            if (options.Containers)
            {
                var runtime = Environment.GetEnvironmentVariable("PORTIA_SCALE_WORKER_IMAGE") ?? "mcr.microsoft.com/dotnet/aspnet:latest";

                foreach (var argument in new[]
                         {
                             "run", "-i", "--name", containerName, "--network", ScaleBroker.Network, "--restart", "no",
                             "--cpus", "0.5", "--memory", "512m", "--memory-swap", "512m",
                             "-v", $"{Path.GetDirectoryName(assembly)}:/app:ro"
                         })
                {
                    info.ArgumentList.Add(argument);
                }

                foreach (var variable in options.WorkerEnvironment)
                {
                    info.ArgumentList.Add("--env");
                    info.ArgumentList.Add(variable);
                }

                info.ArgumentList.Add(runtime);
                info.ArgumentList.Add("dotnet");
                info.ArgumentList.Add($"/app/{Path.GetFileName(assembly)}");
            }
            else
            {
                info.ArgumentList.Add(assembly);
            }

            foreach (var argument in new[]
                     {
                         WorkerCommand, "--run", shape.Run,
                         "--projectors", shape.Projectors.ToString(CultureInfo.InvariantCulture),
                         "--reactors", shape.Reactors.ToString(CultureInfo.InvariantCulture),
                         "--areas", shape.Areas.ToString(CultureInfo.InvariantCulture),
                         "--tenants", shape.Tenants.ToString(CultureInfo.InvariantCulture),
                         "--endpoint", options.Containers ? "ws://fitz:4090/ws" : endpoint.ToString(), "--worker", index.ToString(CultureInfo.InvariantCulture),
                         "--lease-ttl", ((int)options.LeaseTtl.TotalSeconds).ToString(CultureInfo.InvariantCulture),
                     })
            {
                info.ArgumentList.Add(argument);
            }

            if (installation is not null)
            {
                info.ArgumentList.Add("--installation-events");
                info.ArgumentList.Add(installation.EventCount.ToString(CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--api-routes");
                info.ArgumentList.Add(installation.ApiRoutes.ToString(CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--installation-read-mode");
                info.ArgumentList.Add(installation.ReadMode.ToString());
                info.ArgumentList.Add("--installation-command-reactors");
                info.ArgumentList.Add(installation.CommandReactors.ToString(CultureInfo.InvariantCulture));

                if (installation.MaximumConcurrentPasses is { } passes)
                {
                    info.ArgumentList.Add("--installation-passes");
                    info.ArgumentList.Add(passes.ToString(CultureInfo.InvariantCulture));
                }
            }

            return new Worker(Process.Start(info)!, index, probes)
            {
                ContainerName = options.Containers ? containerName : null
            };
        }

        internal object Describe() => new
        {
            worker = Index,
            active = Active,
            ready = Ready,
            killed = Killed,
            workingSetMegabytes = Interlocked.Read(ref _workingSet),
            cgroupMemoryBytes = CgroupMemory,
            peakCgroupMemoryBytes = PeakCgroupMemory,
            cgroupOomEvents = OomEvents,
            gcPauseMilliseconds = Volatile.Read(ref _gcPauseMilliseconds),
            cgroupMemoryMegabytes = CgroupMemory / 1_048_576,
            peakCgroupMemoryMegabytes = PeakCgroupMemory / 1_048_576,
            managedHeapMegabytes = Interlocked.Read(ref _managedHeap) / 1_048_576,
            managedCommittedMegabytes = Interlocked.Read(ref _managedCommitted) / 1_048_576,
            allocatedMegabytes = Interlocked.Read(ref _allocated) / 1_048_576,
            limitsVerified = HasExpectedLimits,
            peakHeadroomPercent = HasExpectedLimits ? Math.Round((1 - PeakCgroupMemory / (512.0 * 1_048_576)) * 100, 1) : (double?)null,
            exceptions = _exceptions
        };

        internal async Task WaitForSampleAsync(CancellationToken ct)
        {
            var before = Interlocked.Read(ref _samples);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));

            while (Interlocked.Read(ref _samples) == before)
                await Task.Delay(100, deadline.Token);
        }

        internal async Task KillAsync()
        {
            Killed = true;

            if (ContainerName is not null)
                await ScaleBroker.DockerAsync(CancellationToken.None, "kill", ContainerName);
            else
                _process.Kill(entireProcessTree: true);
        }

        internal async Task StopAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            try
            {
                if (!Killed && !_process.HasExited)
                    _process.StandardInput.Close();

                try
                {
                    await _process.WaitForExitAsync(deadline.Token);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    if (ContainerName is not null)
                        await ScaleBroker.DockerAsync(CancellationToken.None, "kill", ContainerName);
                    else
                        _process.Kill(entireProcessTree: true);

                    await _process.WaitForExitAsync(CancellationToken.None);
                }

                await Task.WhenAll(_reader, _errors);
                ExitCode = _process.ExitCode;

                if (ContainerName is not null)
                {
                    var state = (await ScaleBroker.DockerAsync(CancellationToken.None, "inspect", "--format",
                        "{{.State.OOMKilled}} {{.RestartCount}} {{.Image}}", ContainerName)).Trim().Split(' ');
                    ContainerOomKilled = bool.Parse(state[0]);
                    ContainerRestartCount = int.Parse(state[1], CultureInfo.InvariantCulture);
                    Image = state[2];
                }
            }
            finally
            {
                _process.Dispose();

                if (ContainerName is not null)
                    await ScaleBroker.DockerAsync(CancellationToken.None, "rm", "-f", ContainerName);
            }
        }

        internal bool ContainerOomKilled { get; private set; }
        internal int ContainerRestartCount { get; private set; }

        async Task ReadAsync(ConcurrentDictionary<Guid, ProbeState> probes)
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (!line.StartsWith('{'))
                    continue;

                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;

                switch (root.GetProperty("kind").GetString())
                {
                    case "status":
                        Volatile.Write(ref _cpu, root.GetProperty("cpuSeconds").GetDouble());
                        Interlocked.Exchange(ref _workingSet, root.GetProperty("workingSetMegabytes").GetInt64());
                        Interlocked.Exchange(ref _cgroupMemory, root.GetProperty("cgroupMemoryBytes").GetInt64());
                        Interlocked.Exchange(ref _peakCgroupMemory, root.GetProperty("cgroupPeakMemoryBytes").GetInt64());

                        if (root.TryGetProperty("cgroupOomEvents", out var oom))
                            Interlocked.Exchange(ref _oomEvents, oom.GetInt64());

                        if (root.TryGetProperty("gcPauseMilliseconds", out var pause))
                            Volatile.Write(ref _gcPauseMilliseconds, pause.GetDouble());

                        Interlocked.Exchange(ref _managedHeap, root.GetProperty("managedHeapBytes").GetInt64());
                        Interlocked.Exchange(ref _managedCommitted, root.GetProperty("managedCommittedBytes").GetInt64());
                        Interlocked.Exchange(ref _allocated, root.GetProperty("allocatedBytes").GetInt64());
                        Interlocked.Exchange(ref _memoryLimit, root.GetProperty("cgroupMemoryLimitBytes").GetInt64());
                        Interlocked.Exchange(ref _swapLimit, root.GetProperty("cgroupSwapMaxBytes").GetInt64());
                        _cpuLimit = root.GetProperty("cgroupCpuMax").GetString();
                        _exceptions = root.GetProperty("exceptions").GetRawText() + " " +
                                      root.GetProperty("samples").GetRawText();
                        if (root.TryGetProperty("installationEmitTicks", out var emit) && emit.GetInt64() > 0)
                        {
                            Volatile.Write(ref _apiRoutes, root.GetProperty("routeCount").GetInt32());
                            Interlocked.Exchange(ref _handled, root.GetProperty("handled").GetInt64());
                            Interlocked.Exchange(ref _effectBatches, root.GetProperty("effectBatches").GetInt64());
                            Interlocked.Exchange(ref _eventBodyBytes, root.GetProperty("eventBodyBytes").GetInt64());
                            Interlocked.Exchange(ref _filteredReads, root.GetProperty("filteredReads").GetInt64());
                            Volatile.Write(ref _processorErrors, root.GetProperty("exceptions").EnumerateObject()
                                .ToDictionary(item => item.Name, item => item.Value.GetInt64()));
                            Interlocked.Exchange(ref _installationEmitTicks, emit.GetInt64());
                        }

                        Interlocked.Exchange(ref _active, root.GetProperty("active").GetInt64());
                        Interlocked.Exchange(ref _ready, root.GetProperty("ready").GetInt64());

                        // A prior worker build does not report this.
                        if (root.TryGetProperty("readyStarts", out var readyStarts))
                            Interlocked.Exchange(ref _readyStarts, readyStarts.GetInt64());

                        Interlocked.Increment(ref _samples);
                        break;
                    case "handled" when probes.TryGetValue(root.GetProperty("probe").GetGuid(), out var probe):
                        probe.Record(root.GetProperty("at").GetInt64());
                        break;
                    case "lease-losses":
                        LeaseLossReports = root.GetProperty("count").GetInt64();
                        break;
                    case "installation-totals":
                        Commands = root.GetProperty("commands").Deserialize<ScaleCommandLatency>();
                        ReactorCheckpointCommits = root.GetProperty("reactorCheckpointCommits").GetInt64();
                        ProjectorCheckpointCommits = root.GetProperty("projectorCheckpointCommits").GetInt64();
                        break;
                }
            }
        }

    }

    /// <summary>Counts ownership and initial catch-up from Portia's workload instruments.</summary>
    sealed class WorkloadCounts : IDisposable
    {
        readonly System.Diagnostics.Metrics.MeterListener _listener = new();
        long _active;
        long _ready;
        long _readyStarts;
        long _reactorCheckpointCommits;
        long _projectorCheckpointCommits;

        internal WorkloadCounts()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName &&
                    instrument.Name is "portia.workload.active" or "portia.workload.ready"
                        or "portia.processor.batch.duration")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                if (instrument.Name == "portia.workload.active")
                {
                    Interlocked.Add(ref _active, value);
                    return;
                }

                Interlocked.Add(ref _ready, value);

                if (value > 0)
                    Interlocked.Add(ref _readyStarts, value);
            });
            // Every successful processor batch ends in exactly one checkpoint commit.
            _listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                string? runner = null;
                var committed = false;

                foreach (var tag in tags)
                {
                    if (tag.Key == "portia.runner.name")
                        runner = tag.Value as string;
                    else if (tag.Key == "portia.outcome")
                        committed = tag.Value is "success";
                }

                if (committed && runner == "reactor")
                    Interlocked.Increment(ref _reactorCheckpointCommits);
                else if (committed)
                    Interlocked.Increment(ref _projectorCheckpointCommits);
            });
            _listener.Start();
        }

        internal long Active => Interlocked.Read(ref _active);
        internal long Ready => Interlocked.Read(ref _ready);
        internal long ReadyStarts => Interlocked.Read(ref _readyStarts);
        internal long ReactorCheckpointCommits => Interlocked.Read(ref _reactorCheckpointCommits);
        internal long ProjectorCheckpointCommits => Interlocked.Read(ref _projectorCheckpointCommits);

        public void Dispose() => _listener.Dispose();
    }
}
