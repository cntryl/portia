using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Cntryl.Fitz;
using Cntryl.Portia.Testing;

namespace Cntryl.Portia;

static partial class PatternScaleFleet
{
    // Latency the broker adds between reading a request and handing it to the service that runs it.
    const string RequestQueueing = "fitz_session_ingress_handoff_latency_us";

    static readonly string[] Refusals =
        ["reject", "backpressure", "overload", "timeout", "exhausted", "drops", "limit_reached", "refused"];

    /// <summary>
    ///     Restarts the broker under the whole fleet. Its leases live in memory, so every worker loses every
    ///     shard and every processor starts again. Events appended the moment the broker is back show whether
    ///     new work waits behind processors that have nothing to do.
    /// </summary>
    static async Task RestartBrokerAsync(
        ScaleBroker broker,
        BrokerMetrics metrics,
        FitzClient client,
        ScaleShape shape,
        PatternScaleOptions options,
        List<Worker> workers,
        FitzEventStore events,
        ConcurrentDictionary<Guid, ProbeState> probes,
        PatternScaleDurability durability,
        PatternScaleBenchmark.PhaseLog log,
        Random random,
        CancellationToken ct
    )
    {
        var fleet = new FleetRunOptions { MembershipSelector = shape.MembershipSelector };
        var shards = FitzWorkloadShards.Route(fleet, 0)[..^1] + "*";
        await Task.WhenAll(workers.Select(worker => worker.WaitForSampleAsync(ct)));
        var startsBefore = workers.Sum(worker => worker.ReadyStarts);
        var stopped = Stopwatch.GetTimestamp();
        _ = await ScaleBroker.DockerAsync(ct, "restart", broker.Container);
        _ = await UntilAvailableAsync(() => client.Lease.ListAsync(shards, limit: 1, ct: ct));
        var available = Stopwatch.GetTimestamp();
        using var sampling = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cpu = SampleCpuAsync(broker.Container, sampling.Token);
        var arrivals = Enumerable.Range(0, options.Samples).Select(_ => AppendAsync()).ToArray();
        double? owned = null, ran = null;
        var series = new List<object>();
        var sampled = available;

        while (Stopwatch.GetElapsedTime(available) < options.Startup && (owned is null || ran is null))
        {
            EnsureNoUnexpectedExits(workers, "broker restart");
            var held = (await client.Lease.ListAsync(shards, limit: fleet.ShardCount + 1, ct: ct)).Items.Count;
            var started = workers.Sum(worker => worker.ReadyStarts) - startsBefore;

            if (held == fleet.ShardCount)
                owned ??= Seconds(available);

            // Ready alone could still be the count from before the restart.
            if (started >= shape.Workloads && AllReady(workers, shape.Workloads))
                ran ??= Seconds(available);

            if (Stopwatch.GetElapsedTime(sampled) >= TimeSpan.FromSeconds(1))
            {
                series.Add(new { at = Seconds(available), shards = held, active = Active(workers), started });
                sampled = Stopwatch.GetTimestamp();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }

        var reload = await metrics.ScrapeAsync(ct);
        var seconds = Stopwatch.GetElapsedTime(available).TotalSeconds;
        await sampling.CancelAsync();
        var handled = await Task.WhenAll(arrivals);
        var late = handled.Count(arrival => arrival.All is null);
        await log.WriteAsync("broker.restart", new
        {
            outageSeconds = Math.Round(Stopwatch.GetElapsedTime(stopped, available).TotalSeconds, 1),
            allShardsOwnedSeconds = owned,
            allProcessorsRanSeconds = ran,
            arrivals = new
            {
                count = handled.Length,
                unhandled = late,
                appendToFirstMs = Percentiles([.. handled.Select(arrival => arrival.First).OfType<double>()]),
                appendToAllMs = Percentiles([.. handled.Select(arrival => arrival.All).OfType<double>()])
            },
            brokerCpuPercent = await cpu,
            requestsPerSecond = Math.Round(reload.GetValueOrDefault("fitz_messages_received_total").Value / seconds),
            // The broker's counters restart with it, so these all belong to the reload.
            requestQueueing = reload.Where(pair => pair.Key.StartsWith(RequestQueueing, StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key[RequestQueueing.Length..], pair => pair.Value.Value),
            refusals = reload.Where(pair => pair.Value.Type == "counter" && pair.Value.Value > 0 &&
                    Refusals.Any(kind => pair.Key.Contains(kind, StringComparison.Ordinal)))
                .ToDictionary(pair => pair.Key, pair => pair.Value.Value),
            series,
            perWorker = workers.Select(worker => worker.Describe())
        });

        if (owned is null)
            throw new TimeoutException("The fleet did not own every shard again within the startup limit.");

        PatternScaleQualification.RequireRecovery(ran is not null, Ready(workers), shape.Workloads);
        PatternScaleQualification.RequireAllProbesHandled("broker.restart", handled.Length,
            new Dictionary<string, int> { ["timed_out"] = late });

        foreach (var arrival in handled)
            await durability.VerifyAsync(arrival.Tenant, arrival.Area, arrival.Id, options.Probe, ct);

        async Task<(string Tenant, string Area, Guid Id, double? First, double? All)> AppendAsync()
        {
            var (tenant, area, id) = (shape.Tenant(random.Next(shape.Tenants)), shape.Area(random.Next(shape.Areas)), Guid.NewGuid());
            var probe = probes[id] = new ProbeState(shape.ProcessorsInArea(area));
            var aggregate = Uuid.CreateVersion4();
            probe.Appended = DateTimeOffset.UtcNow.UtcTicks;
            await events.AppendAsync(new EventStreamAddress(tenant, area, aggregate.ToString()), 0,
                [DomainEventSeed.Attach(new ScaleBenchmarkEvent(id), aggregate, 1)], ct);

            // An arrival can wait for the whole reload, so it gets the same limit.
            return await Task.WhenAny(probe.Done.Task, Task.Delay(options.Startup, ct)) == probe.Done.Task
                ? (tenant, area, id, Milliseconds(probe.First), Milliseconds(probe.Last))
                : (tenant, area, id, probe.First == 0 ? null : Milliseconds(probe.First), null);

            double Milliseconds(long at) => TimeSpan.FromTicks(at - probe.Appended).TotalMilliseconds;
        }

        async Task<T> UntilAvailableAsync<T>(Func<Task<T>> request)
        {
            while (true)
            {
                try
                {
                    return await request();
                }
                catch (Exception) when (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(stopped) < options.Startup)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                }
            }
        }
    }

    // Each reading covers about the last second of the container's CPU, where 100 is one full CPU.
    static async Task<object> SampleCpuAsync(string container, CancellationToken ct)
    {
        var readings = new List<double>();

        try
        {
            while (true)
            {
                var percent = (await ScaleBroker.StatsAsync(container, ct)).Split('%')[0];
                readings.Add(double.Parse(percent, CultureInfo.InvariantCulture));
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
        }

        return readings.Count == 0
            ? new { samples = 0 }
            : new { samples = readings.Count, average = Math.Round(readings.Average(), 1), max = readings.Max() };
    }
}
