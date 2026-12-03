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
static class PatternScaleFleet
{
    const string WorkerCommand = "pattern-scale-worker";
    const string LeaseExpirations = "fitz_lease_forced_releases_total";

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
        var started = Stopwatch.GetTimestamp();
        var probes = new ConcurrentDictionary<Guid, ProbeState>();
        var workers = Enumerable.Range(0, options.Workers!.Value)
            .Select(index => Worker.Start(index, shape, endpoint, options, probes)).ToList();

        try
        {
            // Startup: until the workers' active workloads cover the shape.
            var peak = 0L;

            while (Stopwatch.GetElapsedTime(started) < options.Startup)
            {
                peak = Math.Max(peak, Active(workers));

                if (Active(workers) >= shape.Workloads)
                    break;

                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }

            await log.WriteAsync("startup", new
            {
                reachedAllActive = Active(workers) >= shape.Workloads,
                active = Active(workers),
                expected = shape.Workloads,
                peakActive = peak,
                seconds = Seconds(started),
                perWorker = workers.Select(worker => worker.Describe()),
                broker = metrics is null ? null
                    : BrokerMetrics.Delta(startupBroker, await metrics.ScrapeAsync(ct), Stopwatch.GetElapsedTime(started).TotalSeconds)
            });

            // Ownership is visible before a workload can enter its first bounded pass. Only start
            // append-to-handler probes once the fleet has caught up and can receive wakeups.
            while (Stopwatch.GetElapsedTime(started) < options.Startup && !AllReady(workers, shape.Workloads))
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);

            var allReady = AllReady(workers, shape.Workloads);
            await log.WriteAsync("readiness", new
            {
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
                throw new TimeoutException("The fleet did not complete its initial catch-up within the startup limit.");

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
            await ProbeAsync("wakeup", shape, options, events, probes, log, ct);

            if (metrics is not null)
            {
                var afterLoad = await metrics.ScrapeAsync(ct);
                double? leaseExpirations = startupBroker.TryGetValue(LeaseExpirations, out var before) &&
                                           afterLoad.TryGetValue(LeaseExpirations, out var after)
                    ? after.Value - before.Value
                    : null;
                await log.WriteAsync("load", new { leaseExpirations });
            }

            if (options.KillWorker && workers.Count > 1)
            {
                // Recovery: the survivors must re-own the killed worker's shards and catch them up.
                // Kill the worker owning the most work, so recovery moves real shards.
                var victim = workers.OrderByDescending(worker => worker.Active).First();
                var killed = Stopwatch.GetTimestamp();
                victim.Kill();
                var survivors = workers.Where(worker => !ReferenceEquals(worker, victim)).ToList();
                var recovered = false;
                var survivorPeak = 0L;

                while (Stopwatch.GetElapsedTime(killed) < options.LeaseTtl + options.Startup)
                {
                    survivorPeak = Math.Max(survivorPeak, Active(survivors));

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

                if (recovered)
                    await ProbeAsync("wakeup.after_recovery", shape, options, events, probes, log, ct);
            }
        }
        finally
        {
            var stopping = Stopwatch.GetTimestamp();
            await Task.WhenAll(workers.Select(worker => worker.StopAsync()));
            await log.WriteAsync("shutdown", new
            {
                seconds = Seconds(stopping),
                exitCodes = workers.Select(worker => worker.ExitCode).ToArray(),
                leaseLossReports = workers.Select(worker => worker.LeaseLossReports).ToArray(),
                errors = workers.Select(worker => worker.LastError).ToArray()
            });
        }

    }

    static async Task ProbeAsync(
        string phase,
        ScaleShape shape,
        PatternScaleOptions options,
        FitzEventStore events,
        ConcurrentDictionary<Guid, ProbeState> probes,
        PatternScaleBenchmark.PhaseLog log,
        CancellationToken ct
    )
    {
        var random = new Random(shape.Tenants);
        var first = new List<double>();
        var all = new List<double>();
        var failures = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var sample = 0; sample < options.Samples; sample++)
        {
            var tenant = shape.Tenant(random.Next(shape.Tenants));
            var area = shape.Area(random.Next(shape.Areas));
            var id = Guid.NewGuid();
            var probe = probes[id] = new ProbeState(shape.ProcessorsInArea(area));
            var aggregate = Uuid.CreateVersion4();
            string outcome;

            try
            {
                probe.Appended = DateTimeOffset.UtcNow.UtcTicks;
                await events.AppendAsync(new EventStreamAddress(tenant, area, aggregate.ToString()), 0,
                    [DomainEventSeed.Attach(new ScaleBenchmarkEvent(id), aggregate, 1)], ct);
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
            failures,
            appendToFirstMs = Percentiles(first),
            appendToAllMs = Percentiles(all),
            duplicateHandling = probes.Values.Sum(probe => Math.Max(0, probe.Handled - probe.Expected))
        });
    }

    /// <summary>The worker process: hosts every workload of the shape and reports on standard output.</summary>
    internal static async Task<int> WorkerAsync(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var index = 0; index + 1 < args.Length; index += 2)
            values[args[index].TrimStart('-')] = args[index + 1];

        var shape = new ScaleShape(values["run"], Int("projectors"), Int("reactors"), Int("areas"), Int("tenants"));
        var worker = Int("worker");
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
        var observations = new ScaleObservations(id => Write(new { kind = "handled", worker, probe = id, at = DateTimeOffset.UtcNow.UtcTicks }));
        var exceptions = new ExceptionCountingLoggerProvider();
        using var meters = new WorkloadCounts();
        await using var host = new ScaleHost(client, shape, observations, new ScaleCounters(), exceptions,
            TimeSpan.FromSeconds(Int("lease-ttl")), values["operations"] == "true", coordination);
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
                    cpuSeconds = process.TotalProcessorTime.TotalSeconds,
                    workingSetMegabytes = process.WorkingSet64 / 1_048_576,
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
        return 0;

        int Int(string name) => int.Parse(values[name], CultureInfo.InvariantCulture);
    }

    static long Active(IEnumerable<Worker> workers) => workers.Where(worker => !worker.Killed).Sum(worker => worker.Active);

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
        long _active;
        long _ready;
        double _cpu;
        long _workingSet;
        string? _exceptions;

        Worker(Process process, int index, ConcurrentDictionary<Guid, ProbeState> probes)
        {
            _process = process;
            Index = index;
            _reader = Task.Run(() => ReadAsync(probes));
            _ = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                    LastError = line;
            });
        }

        internal int Index { get; }
        internal long Active => Interlocked.Read(ref _active);
        internal long Ready => Interlocked.Read(ref _ready);
        internal double CpuSeconds => Volatile.Read(ref _cpu);
        internal bool Killed { get; private set; }
        internal string? LastError { get; private set; }
        internal int? ExitCode { get; private set; }
        internal long? LeaseLossReports { get; private set; }

        internal static Worker Start(
            int index,
            ScaleShape shape,
            Uri endpoint,
            PatternScaleOptions options,
            ConcurrentDictionary<Guid, ProbeState> probes
        )
        {
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            foreach (var argument in new[]
                     {
                         typeof(PatternScaleFleet).Assembly.Location, WorkerCommand, "--run", shape.Run,
                         "--projectors", shape.Projectors.ToString(CultureInfo.InvariantCulture),
                         "--reactors", shape.Reactors.ToString(CultureInfo.InvariantCulture),
                         "--areas", shape.Areas.ToString(CultureInfo.InvariantCulture),
                         "--tenants", shape.Tenants.ToString(CultureInfo.InvariantCulture),
                         "--endpoint", endpoint.ToString(), "--worker", index.ToString(CultureInfo.InvariantCulture),
                         "--lease-ttl", ((int)options.LeaseTtl.TotalSeconds).ToString(CultureInfo.InvariantCulture),
                         "--operations", options.Operations ? "true" : "false"
                     })
            {
                info.ArgumentList.Add(argument);
            }

            return new Worker(Process.Start(info)!, index, probes);
        }

        internal object Describe() => new
        {
            worker = Index,
            active = Active,
            ready = Ready,
            killed = Killed,
            workingSetMegabytes = Interlocked.Read(ref _workingSet),
            exceptions = _exceptions
        };

        internal void Kill()
        {
            Killed = true;
            _process.Kill(entireProcessTree: true);
        }

        internal async Task StopAsync()
        {
            if (!Killed)
                _process.StandardInput.Close();

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            try
            {
                await _process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync(CancellationToken.None);
            }

            await _reader;
            ExitCode = _process.ExitCode;
            _process.Dispose();
        }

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
                        Interlocked.Exchange(ref _active, root.GetProperty("active").GetInt64());
                        Interlocked.Exchange(ref _ready, root.GetProperty("ready").GetInt64());
                        Volatile.Write(ref _cpu, root.GetProperty("cpuSeconds").GetDouble());
                        Interlocked.Exchange(ref _workingSet, root.GetProperty("workingSetMegabytes").GetInt64());
                        _exceptions = root.GetProperty("exceptions").GetRawText() + " " +
                                      root.GetProperty("samples").GetRawText();
                        break;
                    case "handled" when probes.TryGetValue(root.GetProperty("probe").GetGuid(), out var probe):
                        probe.Record(root.GetProperty("at").GetInt64());
                        break;
                    case "lease-losses":
                        LeaseLossReports = root.GetProperty("count").GetInt64();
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

        internal WorkloadCounts()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName &&
                    instrument.Name is "portia.workload.active" or "portia.workload.ready")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                if (instrument.Name == "portia.workload.active")
                    Interlocked.Add(ref _active, value);
                else
                    Interlocked.Add(ref _ready, value);
            });
            _listener.Start();
        }

        internal long Active => Interlocked.Read(ref _active);
        internal long Ready => Interlocked.Read(ref _ready);

        public void Dispose() => _listener.Dispose();
    }
}
