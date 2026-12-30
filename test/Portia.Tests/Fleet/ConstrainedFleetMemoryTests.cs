using System.Diagnostics;
using static Cntryl.Portia.DurabilityIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Qualifies worker memory admission with real cgroup limits, leases, and durable progress.</summary>
[Trait("Category", "FleetQualification")]
public sealed class ConstrainedFleetMemoryTests
{
    /// <summary>Serial work and lease renewals survive pressure and the worker reopens after an emergency.</summary>
    [Fact]
    public async Task ShouldKeepProgressAndLeasesGivenSustainedMemoryPressureAndLiveLimitIncrease()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        var ct = deadline.Token;
        await using var fleet = await ConstrainedFleet.CreateAsync(3, ct, cpuQuota: "0.25");
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(ConstrainedFleet.Realm, "source", id.ToString());
        var facts = new List<ValueChanged>();
        var gaps = new List<TimeSpan>();
        await fleet.SignalAsync("dependency", ct);
        await Task.WhenAll(fleet.Workers.Select(worker => DockerAsync("start", worker)));
        var before = await AppendAsync();
        var ordinary = await fleet.UntilAsync(state => state.All(item => item.Recovered) &&
            state.Sum(item => item.Ready) == ConstrainedFleet.ProcessorCount && state.Sum(item => item.Active) == 256, ct);
        await fleet.UntilProgressAsync(before, ct);
        var original = await fleet.InventoryAsync(ct);
        var probes = fleet.WorkerIds.Select(worker =>
        {
            var shards = ConstrainedFleet.ShardsOf(worker, fleet.WorkerIds);
            var reactor = Enumerable.Range(0, ConstrainedFleet.ReactorCount).Select(ConstrainedFleet.Reactor)
                .First(name => shards.Contains(ConstrainedFleet.ShardOf(name)));
            return new CheckpointIdentity(reactor, ConstrainedFleet.Source);
        }).ToArray();

        try
        {
            // Act
            await fleet.SignalAsync("serial-memory", ct);
            await fleet.UntilAsync(state => state.All(item => item.Target == 1 && item.AdmissionReason == "host_memory_critical"), ct);

            for (var index = 0; index < 3; index++)
            {
                var started = Stopwatch.GetTimestamp();
                var expected = await AppendAsync();
                await UntilProbesAsync(expected, TimeSpan.FromSeconds(15));
                gaps.Add(Stopwatch.GetElapsedTime(started));
            }

            await fleet.SignalAsync("emergency-memory", ct);
            var emergency = await fleet.UntilAsync(state => state.All(item => item.Target == 0 &&
                item.AdmissionReason == "host_memory_emergency"), ct);
            var pausedTail = await AppendAsync();
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            var during = await Task.WhenAll(probes.Select(probe => fleet.Checkpoints.LoadAsync(probe, ct).AsTask()));
            var pausedInventory = await fleet.InventoryAsync(ct);

            var reopening = Stopwatch.GetTimestamp();
            fleet.Clear("emergency-memory");
            fleet.Clear("serial-memory");
            using var resume = CancellationTokenSource.CreateLinkedTokenSource(ct);
            resume.CancelAfter(TimeSpan.FromSeconds(5));
            await fleet.UntilAsync(state => state.All(item => item.Target > 0), resume.Token);
            var resumedWithin = Stopwatch.GetElapsedTime(reopening);
            await UntilProbesAsync(pausedTail, TimeSpan.FromSeconds(15));

            await fleet.SignalAsync("serial-memory", ct);
            await fleet.UntilAsync(state => state.All(item => item.Target == 1 && item.AdmissionReason == "host_memory_critical"), ct);
            await fleet.SignalAsync("hold-memory", ct);
            fleet.Clear("serial-memory");
            await Task.WhenAll(fleet.Workers.Select(worker => DockerAsync("update", "--memory", "1g", "--memory-swap", "1g", worker)));
            var restored = await fleet.UntilAsync(state => state.All(item => item.Recovered && item.Target > 1 &&
                item.MemoryLimit == 1024L * 1024 * 1024), ct);
            var finalTail = await AppendAsync();
            await fleet.UntilProgressAsync(finalTail, ct);
            var final = await fleet.InventoryAsync(ct);
            var effects = await fleet.ReadEventsAsync("effects", ct);
            var models = await fleet.ReadModelsAsync(ct);
            var containers = await Task.WhenAll(fleet.Workers.Select(worker => DockerAsync("inspect", "--format",
                "{{.State.Running}} {{.State.OOMKilled}} {{.RestartCount}}", worker)));

            // Assert
            Assert.All(ordinary, worker => Assert.InRange(worker.PeakMemoryBytes, 1, 512L * 1024 * 1024 * 9 / 10));
            Assert.All(gaps, gap => Assert.InRange(gap, TimeSpan.Zero, TimeSpan.FromSeconds(15)));
            Assert.All(during, progress => Assert.NotEqual(pausedTail, progress.Cursor));
            Assert.All(emergency, worker => Assert.Equal(0, worker.OomEvents));
            Assert.InRange(resumedWithin, TimeSpan.Zero, TimeSpan.FromSeconds(5));
            Assert.All(containers, state => Assert.Equal("true false 0", state.Trim()));
            Assert.All(restored, worker =>
            {
                Assert.Equal(0, worker.OomEvents);
                Assert.Equal(0, worker.LeaseLosses);
            });
            Assert.Equal(256, final.Count);
            Assert.All(original, lease =>
            {
                Assert.Equal(lease.Value.HolderIncarnation, pausedInventory[lease.Key].HolderIncarnation);
                Assert.Equal(lease.Value.AcquiredAt, final[lease.Key].AcquiredAt);
                Assert.True(final[lease.Key].Renewals > lease.Value.Renewals);
            });
            Assert.Equal(ConstrainedFleet.ExpectedEffects([.. facts]).Keys.Order(), effects.Select(item => item.Event.Metadata.EventId).Order());
            Assert.All(models, value => Assert.Equal(facts.Sum(fact => fact.Value), value));
            TestContext.Current.TestOutputHelper!.WriteLine($"Serial progress gaps: {string.Join(", ", gaps)}. " +
                $"Admission reopened after {resumedWithin}. Peak bytes: {string.Join(", ", restored.Select(worker => worker.PeakMemoryBytes))}.");
        }
        catch
        {
            await fleet.WriteLogsAsync();
            throw;
        }

        async Task<EventCursor> AppendAsync()
        {
            var version = (ulong)facts.Count;
            var fact = DomainEventSeed.Attach(new ValueChanged(1), id, version + 1);
            await fleet.Events.AppendAsync(stream, version, [fact], ct);
            facts.Add(fact);
            return await fleet.Events.GetTailCursorAsync(ConstrainedFleet.Source, ct);
        }

        async Task UntilProbesAsync(EventCursor expected, TimeSpan limit)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(limit);

            while (true)
            {
                var state = await Task.WhenAll(probes.Select(probe => fleet.Checkpoints.LoadAsync(probe, wait.Token).AsTask()));

                if (state.All(progress => progress.Cursor == expected))
                    return;

                await Task.Delay(TimeSpan.FromMilliseconds(100), wait.Token);
            }
        }
    }
}
