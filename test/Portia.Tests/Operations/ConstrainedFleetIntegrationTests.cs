using System.Diagnostics;
using System.Globalization;
using static Cntryl.Portia.OperationalDurabilityIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Checks that the qualification distinguishes capacity recovery from a fresh sampler reading.</summary>
public sealed class FleetObservationTests
{
    /// <summary>The host can have free memory before admission has recovered.</summary>
    [Fact]
    public void ShouldWaitForAdmissionGivenOnlyTheMemorySampleRecovered()
    {
        // Arrange
        var sample = new FleetObservation { Started = true, Pressured = false, Target = 1, Maximum = 2 };

        // Act
        var recovered = sample.Recovered;

        // Assert
        Assert.False(recovered);
    }
}

/// <summary>Exercises cold placement and recovery with isolated, limited worker processes.</summary>
[Trait("Category", "FleetQualification")]
public sealed class ConstrainedFleetIntegrationTests
{
    /// <summary>The fleet catches up, keeps its leases under load, and resumes from durable progress after loss.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(9)]
    public async Task ShouldCatchUpAndRecoverGivenConstrainedWorkers(int workerCount)
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;
        await using var fleet = await ConstrainedFleet.CreateAsync(workerCount, ct);
        var (workerIds, workers) = (fleet.WorkerIds, fleet.Workers);

        try
        {
            var aggregate = Uuid.CreateVersion4();
            var stream = new EventStreamAddress(ConstrainedFleet.Realm, "source", aggregate.ToString());
            var first = DomainEventSeed.Attach(new ValueChanged(7), aggregate, 1);
            var second = DomainEventSeed.Attach(new ValueChanged(11), aggregate, 2);
            var expectedEffects = ConstrainedFleet.ExpectedEffects(first, second);

            // Act
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromMinutes(1));
            var elapsed = Stopwatch.StartNew();
            await Task.WhenAll(workers.Select(worker => DockerAsync("start", worker)));
            await fleet.UntilAsync(state => state.All(item => item.Started), startup.Token);
            var startTimes = await Task.WhenAll(workers.Select(async worker =>
                DateTimeOffset.Parse((await DockerAsync("inspect", "--format", "{{.State.StartedAt}}", worker)).Trim(),
                    CultureInfo.InvariantCulture)));
            await fleet.Events.AppendAsync(stream, 0, [first], ct);
            var cursor = await fleet.Events.GetTailCursorAsync(ConstrainedFleet.Source, ct);
            var initial = await fleet.UntilAsync(state => state.Sum(item => item.Ready) >= ConstrainedFleet.ProcessorCount &&
                state.Sum(item => item.Active) == 256 && state.Sum(item => item.IncompleteBootstraps) == 1, startup.Token);
            var initialLeases = await fleet.InventoryAsync(ct);
            var cold = elapsed.Elapsed;
            var beforeBootstrap = fleet.ReadAll().Sum(item => item.Bootstraps);

            await fleet.SignalAsync("pressure", ct);
            var reduced = await fleet.UntilAsync(state => state.All(item => item.Pressured && item.MemoryLimited), ct);
            var skippedBefore = reduced.Sum(item => item.SkippedSchedules);
            var pressured = await fleet.UntilAsync(state => state.Sum(item => item.SkippedSchedules) > skippedBefore &&
                state.All(item => item.Pressured && item.MemoryLimited), ct);
            var beforePause = await fleet.InventoryAsync(ct);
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

            await fleet.SignalAsync("dependency", ct);
            fleet.Clear("pressure");
            var restored = await fleet.UntilAsync(state => state.All(item => item.Recovered), ct);
            var baseline = restored.Sum(item => item.CompletedSchedules);
            var warmed = await fleet.UntilAsync(state => state.Sum(item => item.Bootstraps) == 1 &&
                state.Sum(item => item.CompletedSchedules) > baseline &&
                state.All(item => item.Recovered && item.IncompleteBootstraps == 0), ct);

            var beforeCpu = await fleet.InventoryAsync(ct);
            await fleet.SignalAsync("cpu", ct);
            await Task.Delay(TimeSpan.FromSeconds(70), ct);
            var afterCpu = await fleet.InventoryAsync(ct);
            fleet.Clear("cpu");
            var remaining = TimeSpan.FromMinutes(6.25) - elapsed.Elapsed;

            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, ct);

            var stable = fleet.ReadAll();
            var health = await Task.WhenAll(workers.Select(worker => DockerAsync("inspect", "--format",
                "{{.State.Running}} {{.State.OOMKilled}} {{.RestartCount}}", worker)));
            var previous = await fleet.ProgressAsync(ct);
            var beforeLoss = await fleet.InventoryAsync(ct);
            var handoffStarted = elapsed.Elapsed;
            await DockerAsync("kill", workers[0]);
            await fleet.Events.AppendAsync(stream, 1, [second], ct);
            var secondCursor = await fleet.Events.GetTailCursorAsync(ConstrainedFleet.Source, ct);
            var takenOver = await WaitForTakeoverAsync(secondCursor, ct);
            var afterLoss = await fleet.InventoryAsync(ct);
            var moved = beforeLoss.Keys.Where(route =>
                beforeLoss[route].HolderIncarnation != afterLoss[route].HolderIncarnation).ToHashSet(StringComparer.Ordinal);
            var displaced = previous.Keys.Where(identity => moved.Contains(
                ConstrainedFleet.ShardOf(identity.ComponentName))).ToArray();
            var movedReactor = displaced.First(identity => identity.ComponentName.StartsWith("reaction", StringComparison.Ordinal));
            var projection = displaced.First(identity => identity.ComponentName.StartsWith("model", StringComparison.Ordinal));
            var staleSave = await Record.ExceptionAsync(() => ((IConditionalProjectionCheckpointStore)fleet.Checkpoints)
                .SaveAsync(movedReactor, previous[movedReactor], previous[movedReactor], ct).AsTask());
            await using var probe = new ProjectionProbe(fleet.Projections, projection.ComponentName);
            var staleBatch = await Record.ExceptionAsync(async () =>
            {
                await using var batch = await probe.BeginAsync(new ProjectionBatchContext(projection, previous[projection]), ct);
                await batch.CommitAsync(previous[projection], ct);
            });
            var recovered = elapsed.Elapsed - handoffStarted;
            using var restart = CancellationTokenSource.CreateLinkedTokenSource(ct);
            restart.CancelAfter(TimeSpan.FromSeconds(65));
            fleet.Clear(workerIds[0]);
            await DockerAsync("start", workers[0]);
            var restarted = await fleet.UntilAsync(state => state.All(item => item.Started) &&
                state.Select(item => (item.Active, item.Ready)).SequenceEqual(initial.Select(item => (item.Active, item.Ready))),
                restart.Token);
            var restoredShards = await fleet.InventoryAsync(ct);
            var effects = await fleet.ReadEventsAsync("effects", ct);
            var bootstraps = await fleet.ReadEventsAsync("bootstrap", ct);
            var projected = await fleet.ReadModelsAsync(ct);
            var lostShards = ConstrainedFleet.ShardsOf(workerIds[0], workerIds);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"Initial coverage after {cold}, recovery after {recovered}, original placement restored after {elapsed.Elapsed}. " +
                $"Observed {stable.Sum(item => item.SkippedSchedules)} skipped and {stable.Sum(item => item.CompletedSchedules)} completed firings. " +
                $"Pressure sample: {string.Join(", ", pressured.Select(item => item.MemoryInUse))} bytes in use.");
            TestContext.Current.TestOutputHelper.WriteLine(
                $"Lease events by worker: {string.Join(", ", initial.Select((item, index) =>
                    $"{workerIds[index]} grants={item.Grants}, released={item.LeaseReleases}, lost={item.LeaseLosses}"))}");

            // Assert
            Assert.InRange(startTimes.Max() - startTimes.Min(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
            Assert.Equal(256, initial.Sum(item => item.Active));
            Assert.Equal(ConstrainedFleet.ProcessorCount, previous.Count);
            Assert.Equal(256, initialLeases.Count);
            Assert.All(initialLeases, lease => Assert.Equal(lease.Value.AcquiredAt, beforeLoss[lease.Key].AcquiredAt));
            Assert.Equal(0, beforeBootstrap);
            Assert.True(pressured.Sum(item => item.SkippedSchedules) > skippedBefore);
            Assert.True(warmed.Sum(item => item.CompletedSchedules) > baseline);
            Assert.Equal(0, stable.Sum(item => item.LostSchedules));
            Assert.Equal(0, stable.Sum(item => item.LeaseLosses));
            Assert.All(pressured, item =>
            {
                Assert.Equal(512L * 1024 * 1024, item.MemoryLimit);
                Assert.Equal(1, item.Target);
                Assert.True(item.Maximum > item.Target);
            });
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
            Assert.Equal(256, restoredShards.Count);
            Assert.All(restoredShards, item =>
            {
                var original = beforePause[item.Key];
                Assert.Equal(lostShards.Contains(item.Key), item.Value.HolderIncarnation != original.HolderIncarnation);
            });
            Assert.Equal(initial.Sum(item => item.Grants), stable.Sum(item => item.Grants));
            Assert.Equal(ConstrainedFleet.ProcessorCount, stable.Sum(item => item.ReadyStarts));
            Assert.All(health, status => Assert.Equal("true false 0", status.Trim()));
            Assert.All(previous.Values, progress => Assert.Equal(cursor, progress.Cursor));
            Assert.True(moved.SetEquals(lostShards));
            Assert.IsType<ProjectionConcurrencyException>(staleSave);
            Assert.IsType<ProjectionConcurrencyException>(staleBatch);
            Assert.Equal(secondCursor, (await fleet.Checkpoints.LoadAsync(movedReactor, ct)).Cursor);
            Assert.Equal(secondCursor, (await probe.LoadCheckpointAsync(projection, ct)).Cursor);
            Assert.Equal(expectedEffects.Count, effects.Count);
            Assert.All(effects, effect =>
            {
                Assert.True(expectedEffects.Remove(effect.Event.Metadata.EventId, out var expected));
                Assert.Equal(expected, Assert.IsType<ValueChanged>(effect.Event).Value);
            });
            Assert.Empty(expectedEffects);
            Assert.Single(bootstraps);
            Assert.Equal(ConstrainedFleet.ProcessorCount, takenOver.Count);
            Assert.All(takenOver.Values, progress => Assert.Equal(secondCursor, progress.Cursor));
            Assert.All(projected, value => Assert.Equal(18, value));

            async Task<Dictionary<CheckpointIdentity, ProjectionCheckpoint>> WaitForTakeoverAsync(
                EventCursor expected,
                CancellationToken token
            )
            {
                using var handoff = CancellationTokenSource.CreateLinkedTokenSource(token);
                handoff.CancelAfter(TimeSpan.FromSeconds(65));
                await fleet.UntilAsync(state => state.Skip(1).Sum(item => item.Active) == 256, handoff.Token);
                return await fleet.UntilProgressAsync(expected, handoff.Token);
            }
        }
        catch
        {
            await fleet.WriteLogsAsync();
            throw;
        }
    }
}
