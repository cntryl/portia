using System.Diagnostics;
using static Cntryl.Portia.OperationalDurabilityIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Stops a limited worker process normally while one of its handlers is slow to finish.</summary>
[Trait("Category", "FleetQualification")]
public sealed class ConstrainedFleetSlowStopTests
{
    /// <summary>
    ///     A deployment sends SIGTERM. The stopping worker's other shards move at once, its slow handler
    ///     finishes what it started, and only then does that last shard move.
    /// </summary>
    [Fact]
    public async Task ShouldMoveOtherShardsPromptlyGivenWorkerStopsWithSlowHandler()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        await using var fleet = await ConstrainedFleet.CreateAsync(3, ct);
        var stopped = fleet.Workers[0];
        var shards = ConstrainedFleet.ShardsOf(fleet.WorkerIds[0], fleet.WorkerIds);
        var slow = Enumerable.Range(0, ConstrainedFleet.ReactorCount).Select(ConstrainedFleet.Reactor)
            .First(reactor => shards.Contains(ConstrainedFleet.ShardOf(reactor)));
        var slowShard = ConstrainedFleet.ShardOf(slow);
        var aggregate = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(ConstrainedFleet.Realm, "source", aggregate.ToString());
        var first = DomainEventSeed.Attach(new ValueChanged(7), aggregate, 1);
        var second = DomainEventSeed.Attach(new ValueChanged(11), aggregate, 2);
        var expectedEffects = ConstrainedFleet.ExpectedEffects(first, second);

        try
        {
            await fleet.SignalAsync("dependency", ct);
            await Task.WhenAll(fleet.Workers.Select(worker => DockerAsync("start", worker)));
            await fleet.Events.AppendAsync(stream, 0, [first], ct);
            await fleet.UntilAsync(state => state.Sum(item => item.Ready) >= ConstrainedFleet.ProcessorCount &&
                state.Sum(item => item.Active) == 256, ct);
            await fleet.UntilProgressAsync(await fleet.Events.GetTailCursorAsync(ConstrainedFleet.Source, ct), ct);
            await fleet.SignalAsync("hold-" + slow, ct);
            await fleet.Events.AppendAsync(stream, 1, [second], ct);
            var tail = await fleet.Events.GetTailCursorAsync(ConstrainedFleet.Source, ct);

            while (!fleet.HasSignal("holding"))
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);

            var before = await fleet.InventoryAsync(ct);

            // Act
            var elapsed = Stopwatch.StartNew();
            var stop = DockerAsync("stop", "--time", "45", stopped);
            var others = await UntilMovedAsync(shards.Where(shard => shard != slowShard));
            var takeover = elapsed.Elapsed;

            if (elapsed.Elapsed < TimeSpan.FromSeconds(12))
                await Task.Delay(TimeSpan.FromSeconds(12) - elapsed.Elapsed, ct);

            var held = await fleet.InventoryAsync(ct);
            var stillStopping = !stop.IsCompleted;
            fleet.Clear("hold-" + slow);
            await stop;
            await UntilMovedAsync([slowShard]);
            var last = elapsed.Elapsed;
            await fleet.UntilProgressAsync(tail, ct);
            var exit = (await DockerAsync("inspect", "--format", "{{.State.ExitCode}} {{.State.OOMKilled}}", stopped)).Trim();
            var effects = await fleet.ReadEventsAsync("effects", ct);
            var models = await fleet.ReadModelsAsync(ct);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"{shards.Count - 1} shards moved {takeover} after SIGTERM and the slow handler's shard after {last}.");

            // Assert
            Assert.InRange(takeover, TimeSpan.Zero, TimeSpan.FromSeconds(10));
            Assert.True(stillStopping);
            Assert.Equal(before[slowShard].HolderIncarnation, held[slowShard].HolderIncarnation);
            Assert.All(others.Where(lease => !shards.Contains(lease.Key)),
                lease => Assert.Equal(before[lease.Key].AcquiredAt, lease.Value.AcquiredAt));
            Assert.Equal("0 false", exit);
            Assert.Equal(expectedEffects, effects.ToDictionary(effect => effect.Event.Metadata.EventId,
                effect => Assert.IsType<ValueChanged>(effect.Event).Value));
            Assert.All(models, value => Assert.Equal(18, value));

            async Task<Dictionary<string, LeaseListItem>> UntilMovedAsync(IEnumerable<string> expected)
            {
                var waiting = expected.ToArray();

                while (true)
                {
                    var leases = await fleet.InventoryAsync(ct);

                    if (waiting.All(shard => leases.TryGetValue(shard, out var lease) &&
                        lease.HolderIncarnation != before[shard].HolderIncarnation))
                    {
                        return leases;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                }
            }
        }
        catch
        {
            await fleet.WriteLogsAsync();
            throw;
        }
    }
}
